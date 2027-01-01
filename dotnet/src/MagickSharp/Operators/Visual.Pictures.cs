using System.Globalization;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

/// <summary>Effects of visual-effects.c that are built from other operators.</summary>
public static partial class Visual
{
    /// <summary>SketchImage(): pencil strokes, made by dodging the image with blurred noise.</summary>
    /// <param name="settings">Supplies -seed. The sequence is that of the original on one thread.</param>
    public static void Sketch(Image image, double radius, double sigma, double angle, MagickSettings settings)
    {
        using Image dodge = Transform.NewCanvas(image, checked(image.Width * 2), checked(image.Height * 2));
        dodge.SetMetaChannels(image.MetaChannels);
        FillWithNoise(dodge, settings);
        Effect.MotionBlur(dodge, radius, sigma, angle);
        Effect.Edge(dodge, radius);
        Thresholds.Clamp(dodge);
        HistogramOperations.Normalize(dodge);
        ColorOperations.Negate(dodge, onlyGray: false);
        ImageGeometry.ParseRegion(dodge, "50%", out Rect half);
        Resize.Apply(dodge, half.Width, half.Height, image.Attributes.Filter);

        using Image original = image.Clone();
        Compositor.Composite(image, dodge, ComposeOperator.ColorDodge, true, 0, 0);
        // Images without alpha are blended as if they were transparent.
        if (!original.HasAlpha) original.AddAlpha(0f);
        Compositor.Composite(image, original, ComposeOperator.Blend, true, 0, 0);
    }

    private static void FillWithNoise(Image image, MagickSettings settings)
    {
        FilterRandom random = FilterRandom.FromSettings(settings);
        int ch = image.Channels;
        if (settings.Option("seed") is null) RowParallel.ForRange(image.Height, image.Stride, (from, to) => Fill(FilterRandom.FromSettings(settings), from, to));
        else Fill(random, 0, image.Height);

        void Fill(FilterRandom source, int from, int to)
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                for (int x = 0, i = 0; i <= row.Length - ch; x++, i += ch)
                {
                    float value = (float)(Quantum.Range * source.Next());
                    row.Slice(i, ch).Fill(value);
                    for (int m = 0; m < image.MetaChannels; m++) image.MutableMetaRow(m, y)[x] = value;
                }
            }
        }
    }

    /// <summary>
    /// PolaroidImage(): the image as a slightly bent instant photo with a shadow, rotated by <paramref name="angle"/>.
    /// </summary>
    /// <param name="caption">Text for the wide bottom edge, or null.</param>
    internal static void Polaroid(Image image, DrawInfo info, string? caption, double angle)
    {
        ImageAttributes a = image.Attributes;
        PixelColor background = a.Background, none = new(0, 0, 0, 0, HasAlpha: true), edge = a.BorderColor;
        int margin = (int)Math.Max(Math.Max(image.Width, image.Height) / 25.0, 10.0), height = image.Height + 2 * margin;
        using Image? text = caption is null ? null : Caption(image, info, PropertyText.Interpret(caption, image));
        if (text is not null) height = checked(height + text.Height);
        using Image picture = Transform.NewBackground(image, checked(image.Width + 2 * margin), height, ref edge);
        Compositor.Composite(picture, image, ComposeOperator.Over, true, margin, margin);
        if (text is not null) Compositor.Composite(picture, text, ComposeOperator.Over, true, margin, image.Height + 3 * margin / 2);
        SetOpaque(picture);
        picture.Attributes.Background = none;
        Shear.Rotate(picture, 90.0);
        Warp.Wave(picture, 0.01 * picture.Height, 2.0 * picture.Width);
        Shear.Rotate(picture, -90.0);
        picture.Attributes.Background = background;

        using Image shadow = picture.Clone();
        Shadow(shadow, 80.0, 2.0, margin / 3, margin / 3);
        Transform.Flop(shadow);
        Compositor.Composite(shadow, picture, ComposeOperator.Over, true, (int)(-0.01 * picture.Width / 2.0), 0);
        shadow.Attributes.Background = none;
        Shear.Rotate(shadow, angle);
        Transform.Trim(shadow, none);
        Transform.Adopt(image, shadow);
        a.Background = none;
    }

    private static Image Caption(Image image, DrawInfo info, string caption)
    {
        info = info.Clone();
        info.Text = CaptionLayout.Break(caption, info, image.Width, split: true, out TextMetrics m, out int feeds);
        double height = (feeds + 1) * (m.Ascent - m.Descent) + 0.5;
        if (!(height < 1 << 20)) throw new MagickException("caption is too long");
        PixelColor paper = image.Attributes.BorderColor;
        Image label = Transform.NewBackground(image, image.Width, Math.Max((int)height, 1), ref paper);
        try
        {
            double y = info.Gravity == Gravity.Undefined ? m.Ascent : 0;
            AnnotatePainter.Annotate(label, info, 0, y);
            return label;
        }
        catch { label.Dispose(); throw; }
    }

    private static void SetOpaque(Image image)
    {
        image.AddAlpha();
        int ch = image.Channels;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            Span<float> row = image.MutableRow(y);
            for (int i = ch - 1; i < row.Length; i += ch) row[i] = Quantum.Opaque;
        });
    }
}
