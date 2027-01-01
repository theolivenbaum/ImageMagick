using System.Runtime.Intrinsics;

namespace MagickSharp.Operators;

/// <summary>Port of MagickCore/decorate.c: borders, bevelled frames and raised edges.</summary>
public static class Decorator
{
    /// <summary>BorderImage(): surrounds the image with its border colour.</summary>
    public static void Border(Image image, int width, int height, ComposeOperator compose)
        => Surround(image, new(width, height, checked(image.Width + 2 * width), checked(image.Height + 2 * height)), 0, 0, image.Attributes.BorderColor, compose);

    /// <summary>
    /// FrameImage(): surrounds the image with a frame of its matte colour, with lit bevels at the outer and inner edge.
    /// </summary>
    public static void Frame(Image image, int width, int height, int outerBevel, int innerBevel, ComposeOperator compose)
        => Surround(image, new(width, height, checked(image.Width + 2 * width), checked(image.Height + 2 * height)), outerBevel, innerBevel,
            image.Attributes.MatteColor, compose);

    /// <summary>
    /// FrameImage() with all of its FrameInfo: <paramref name="frame"/> is the total size and the position of the image in it.
    /// </summary>
    internal static void Frame(Image image, Rect frame, int outerBevel, int innerBevel, ComposeOperator compose)
        => Surround(image, frame, outerBevel, innerBevel, image.Attributes.MatteColor, compose);

    /// <summary>What a frame row is made of, in the order of the samples set up by <see cref="Surround"/>.</summary>
    private enum Paint { Matte, Accentuate, Highlight, Shadow, Trough, Interior }

    /// <summary><paramref name="frame"/> holds the total size and the position of the image inside it.</summary>
    private static void Surround(Image image, Rect frame, int outer, int inner, in PixelColor matte, ComposeOperator compose)
    {
        int bevel = outer + inner;
        int margin = frame.Height - frame.Y - image.Height;
        if (outer < 0 || inner < 0 || frame.X < bevel || frame.Y < bevel || margin < bevel || frame.Width - frame.X - image.Width < bevel)
            throw new MagickException("frame is less than image size");
        PixelColor back = image.Attributes.BorderColor;
        Colorspace space = image.IsGray && !back.IsGray ? Colorspace.sRGB : image.Colorspace;
        Image result = image.CloneEmpty(frame.Width, frame.Height, space, image.HasAlpha || matte.HasAlpha);
        Rect page = image.Attributes.Page;
        if (page.Width != 0 && page.Height != 0)
        {
            page.Width += frame.Width - image.Width;
            page.Height += frame.Height - image.Height;
        }
        result.Attributes.Page = page;

        int ch = result.Channels, width = frame.Width, height = frame.Height, inside = image.Width + 2 * inner;
        float[] samples = new float[6 * ch];
        Store(Paint.Matte, matte);
        Store(Paint.Accentuate, Lighten(matte, 80));
        Store(Paint.Highlight, Lighten(matte, 125));
        Store(Paint.Shadow, Darken(matte, 135));
        Store(Paint.Trough, Darken(matte, 110));
        Store(Paint.Interior, back);

        // The interior stays unwritten when the composite below replaces all of it.
        Span<bool> update = stackalloc bool[5];
        result.GetUpdateFlags(update);
        bool replaced = compose is ComposeOperator.Over or ComposeOperator.SrcOver && !image.HasAlpha && !update[..ch].Contains(false);
        // Rows beside the image, and the plain rows above and below it, are all alike.
        float[] side = new float[result.Stride], plain = new float[result.Stride];
        DrawRow(frame.Y, side);
        if (frame.Y > bevel) DrawRow(outer, plain);
        else if (margin > bevel) DrawRow(height - 1 - outer, plain);
        int left = frame.X * ch, right = left + image.Stride / image.Channels * ch;
        RowParallel.ForRange(height, result.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> d = result.MutableRow(y);
                if (y >= frame.Y && y < frame.Y + image.Height)
                {
                    if (!replaced) { side.CopyTo(d); continue; }
                    side.AsSpan(0, left).CopyTo(d);
                    side.AsSpan(right).CopyTo(d[right..]);
                }
                else if (y >= outer && y < frame.Y - inner || height - 1 - y is int below && below >= outer && below < margin - inner) plain.CopyTo(d);
                else DrawRow(y, d);
            }
        });
        result.SetMetaChannels(image.MetaChannels);
        Compositor.Composite(result, image, compose, true, frame.X, frame.Y);
        image.ReplacePixels(result);
        image.Attributes.Page = page;

        void Store(Paint paint, in PixelColor c)
        {
            Span<float> p = samples.AsSpan((int)paint * ch, ch);
            // SetPixelViaPixelInfo() writes red, green and blue in turn, which in a gray image are one sample.
            p[0] = (float)(result.IsGray ? c.Blue : c.Red);
            if (!result.IsGray) { p[1] = (float)c.Green; p[2] = (float)c.Blue; }
            if (result.ColorChannels == 4) p[3] = (float)c.Black;
            if (result.HasAlpha) p[result.AlphaIndex] = c.HasAlpha ? (float)c.Alpha : Quantum.Opaque;
        }

        void DrawRow(int y, Span<float> d)
        {
            int x = 0, below = height - 1 - y;
            if (y < outer)
            {
                Run(d, ref x, y, Paint.Highlight);
                Run(d, ref x, width - y, Paint.Accentuate);
                Run(d, ref x, width, Paint.Shadow);
                return;
            }
            if (below < outer)
            {
                Run(d, ref x, below, Paint.Highlight);
                Run(d, ref x, width - below, Paint.Trough);
                Run(d, ref x, width, Paint.Shadow);
                return;
            }
            Run(d, ref x, outer, Paint.Highlight);
            int start = frame.X - inner, top = y - (frame.Y - inner), bottom = below - (margin - inner);
            if (top >= 0 && bottom >= 0)
            {
                Run(d, ref x, start, Paint.Matte);
                if (top < inner)
                {
                    Run(d, ref x, start + top, Paint.Shadow);
                    Run(d, ref x, start + inside - top, Paint.Trough);
                    Run(d, ref x, start + inside, Paint.Highlight);
                }
                else if (bottom < inner)
                {
                    Run(d, ref x, start + bottom, Paint.Shadow);
                    Run(d, ref x, start + inside - bottom, Paint.Accentuate);
                    Run(d, ref x, start + inside, Paint.Highlight);
                }
                else
                {
                    Run(d, ref x, frame.X, Paint.Shadow);
                    Run(d, ref x, frame.X + image.Width, Paint.Interior);
                    Run(d, ref x, start + inside, Paint.Highlight);
                }
            }
            Run(d, ref x, width - outer, Paint.Matte);
            Run(d, ref x, width, Paint.Shadow);
        }

        void Run(Span<float> d, ref int x, int end, Paint paint)
        {
            if (end <= x) return;
            Canvas.Repeat(samples.AsSpan((int)paint * ch, ch), d[(x * ch)..(end * ch)]);
            x = end;
        }
    }

    private static PixelColor Lighten(in PixelColor c, int level)
    {
        double modulate = level * 257.0;
        return c with { Red = Mix(c.Red), Green = Mix(c.Green), Blue = Mix(c.Blue), Black = Mix(c.Black) };
        double Mix(double v) => Quantum.Scale * ((Quantum.Range - modulate) * v + Quantum.Range * modulate);
    }

    private static PixelColor Darken(in PixelColor c, int level)
    {
        double k = Quantum.Scale * (level * 257.0);
        return c with { Red = k * c.Red, Green = k * c.Green, Blue = k * c.Blue, Black = k * c.Black };
    }

    /// <summary>RaiseImage(): lightens and darkens the edges in place, as if the image stood out or was sunk in.</summary>
    public static void Raise(Image image, int width, int height, bool raise)
    {
        if (image.Width <= width * 2L || image.Height <= height * 2L)
            throw new MagickException($"size must exceed bevel width `{image.Attributes.FileName}'");
        const int highlight = 190 * 257, accentuate = 135 * 257, shadow = 190 * 257, trough = 135 * 257;
        float light = raise ? Quantum.Range : 0f, dark = raise ? 0f : Quantum.Range;
        int columns = image.Width, rows = image.Height, ch = image.Channels;
        bool[] update = new bool[ch];
        image.GetUpdateFlags(update);
        bool all = !update.Contains(false);
        _ = image.MutablePixels;
        Edge(0, height);
        RowParallel.ForRange(rows - 2 * height, 2L * width * ch, (from, to) =>
        {
            for (int y = height + from; y < height + to; y++)
            {
                Span<float> row = image.MutableRow(y);
                Blend(row[..(width * ch)], highlight, light);
                Blend(row[((columns - width) * ch)..], shadow, dark);
            }
        });
        Edge(rows - height, height);
        MetaPlanes.Update(image, plane => Raise(plane, width, height, raise));

        void Edge(int start, int count) => RowParallel.ForRange(count, image.Stride, (from, to) =>
        {
            for (int y = start + from; y < start + to; y++)
            {
                Span<float> row = image.MutableRow(y);
                bool top = y < height;
                int size = top ? y : rows - y;
                int a = Math.Min(size, columns), b = Math.Max(columns - size, a);
                Blend(row[..(a * ch)], highlight, light);
                Blend(row[(a * ch)..(b * ch)], top ? accentuate : trough, top ? light : dark);
                Blend(row[(b * ch)..], shadow, dark);
            }
        });

        // Moves samples towards a target level (BlendPixelChannels).
        void Blend(Span<float> d, double factor, double target)
        {
            double k = Quantum.Scale * factor, add = Quantum.Scale * target * (Quantum.Range - factor);
            if (!all)
            {
                for (int i = 0; i < d.Length; i++) if (update[i % ch]) d[i] = Quantum.ClampPixel(k * d[i] + add);
                return;
            }
            Vector512<float> scale = Vector512.Create((float)k), offset = Vector512.Create((float)add);
            for (; d.Length >= 16; d = d[16..])
            {
                Vector512<float> v = Vector512.MultiplyAddEstimate(Vector512.Create<float>(d), scale, offset);
                Vector512.MinNative(Vector512.MaxNative(v, Vector512<float>.Zero), Vector512.Create(Quantum.Range)).CopyTo(d);
            }
            for (int i = 0; i < d.Length; i++) d[i] = Quantum.ClampPixel(k * d[i] + add);
        }
    }
}
