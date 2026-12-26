using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Icc;

/// <summary>Applies profiles to images: the colour part of ProfileImage() (MagickCore/profile.c).</summary>
internal static class IccTransform
{
    /// <summary>Converts the pixels from the colours of one profile to those of another, or through a device link.</summary>
    public static void Apply(Image image, IccProfile source, IccProfile? target, IccIntent intent, bool blackPointCompensation)
    {
        // Images have 1, 3 or 4 colour channels: profiles for other numbers of inks are for nothing here.
        IccProfile.ChannelsOf(source.Space);
        IccProfile.ChannelsOf(target?.Space ?? source.Connection);
        IccPipeline pipeline = IccPipeline.Link(target is null ? [(source, intent)] : [(source, intent), (target, intent)], blackPointCompensation);
        // The original goes by the input side of the second profile, which only device links distinguish.
        IccSpace declared = target?.Space ?? source.Connection;
        if (pipeline.Output != declared) throw new MagickException("color spaces of ICC profiles do not match");
        pipeline.Prepare((long)image.Width * image.Height);
        Operators.ImageTypes.SetDirect(image);
        if (declared == IccSpace.Cmyk) ColorspaceTransform.Assign(image, Colorspace.CMYK);
        int inputs = IccProfile.ChannelsOf(pipeline.Input), outputs = IccProfile.ChannelsOf(pipeline.Output);
        Affine[] into = [.. Enumerable.Range(0, inputs).Select(c => Affine.ToSamples(pipeline.Input, c))];
        Affine[] from = [.. Enumerable.Range(0, outputs).Select(c => Affine.ToQuanta(pipeline.Output, c))];
        int ch = image.Channels, colors = image.ColorChannels;
        RowParallel.ForRange(image.Height, 32L * image.Stride, (first, last) =>
        {
            float[] planes = ArrayPool<float>.Shared.Rent(IccPipeline.FloatScratch);
            int[] scratch = ArrayPool<int>.Shared.Rent(IccPipeline.IntScratch);
            for (int y = first; y < last; y++)
            {
                for (Span<float> row = image.MutableRow(y); !row.IsEmpty;)
                {
                    int count = Math.Min(IccStage.Block, row.Length / ch);
                    Span<float> pixels = row[..(count * ch)];
                    row = row[pixels.Length..];
                    for (int c = 0; c < inputs; c++)
                    {
                        Span<float> plane = planes.AsSpan(c * IccStage.Block, IccStage.Block);
                        // Gray images read as equal red, green and blue; others have no black.
                        int o = colors < 3 ? c < 3 ? 0 : -1 : c < colors ? c : -1;
                        if (o < 0) plane.Clear();
                        else for (int i = 0, k = o; i < count && k < pixels.Length; i++, k += ch) plane[i] = pixels[k];
                        plane[count..].Clear();
                        into[c].Apply(plane);
                    }
                    Span<float> result = pipeline.Run(planes, scratch, count);
                    for (int c = 0; c < outputs; c++)
                    {
                        int o = colors < 3 ? 0 : c;
                        // In a gray image red, green and blue are one sample, so the last one stays.
                        if (colors < 3 && c != Math.Min(outputs, 3) - 1) continue;
                        Span<float> plane = result.Slice(c * IccStage.Block, IccStage.Block);
                        from[c].Apply(plane);
                        for (int i = 0, k = o; i < count && k < pixels.Length; i++, k += ch) pixels[k] = plane[i];
                    }
                }
            }
            ArrayPool<float>.Shared.Return(planes);
            ArrayPool<int>.Shared.Return(scratch);
        });
        Colorspace colorspace = declared switch
        {
            IccSpace.Cmyk => Colorspace.CMYK, IccSpace.Gray => Colorspace.Gray, IccSpace.Lab => Colorspace.Lab,
            IccSpace.Xyz => Colorspace.XYZ, _ => Colorspace.sRGB,
        };
        ColorspaceTransform.Assign(image, colorspace);
        image.Attributes.Type = declared switch
        {
            IccSpace.Rgb => image.HasAlpha ? ImageType.TrueColorAlpha : ImageType.TrueColor,
            IccSpace.Cmyk => image.HasAlpha ? ImageType.ColorSeparationAlpha : ImageType.ColorSeparation,
            IccSpace.Gray => image.HasAlpha ? ImageType.GrayscaleAlpha : ImageType.Grayscale,
            _ => image.Attributes.Type,
        };
    }

    /// <summary>
    /// y = c * (b * ((a * x + s) * m + t) / d + u): the scaling by ImageMagick and then by the pixel formats of Little CMS, or
    /// the reverse, in the same steps.
    /// </summary>
    private readonly record struct Affine(double A, double S, double M, double T, double D, double B, double U, double C)
    {
        public static Affine ToSamples(IccSpace space, int channel) => (space, channel) switch
        {
            (IccSpace.Cmyk, _) => new(Quantum.Scale, 0, 100.0, 0, 100.0, 1, 0, 1),
            (IccSpace.Lab, 0) => new(Quantum.Scale, 0, 100.0, 0, 100.0, 1, 0, 1),
            (IccSpace.Lab, _) => new(Quantum.Scale, -0.5, 255.0, 128.0, 255.0, 1, 0, 1),
            (IccSpace.Xyz, _) => new(Quantum.Scale, 0, 1, 0, IccPipeline.MaxXyz, 1, 0, 1),
            _ => new(Quantum.Scale, 0, 1, 0, 1, 1, 0, 1),
        };

        public static Affine ToQuanta(IccSpace space, int channel) => (space, channel) switch
        {
            (IccSpace.Cmyk, _) => new(100.0, 0, 1, 0, 1, 0.01, 0, Quantum.Range),
            (IccSpace.Lab, 0) => new(100.0, 0, 1, 0, 1, 0.01, 0, Quantum.Range),
            (IccSpace.Lab, _) => new(255.0, -128.0, 1, 0, 1, 1.0 / 255.0, 0.5, Quantum.Range),
            (IccSpace.Xyz, _) => new(IccPipeline.MaxXyz, 0, 1, 0, 1, 1, 0, Quantum.Range),
            _ => new(1, 0, 1, 0, 1, 1, 0, Quantum.Range),
        };

        public void Apply(Span<float> plane)
        {
            Vector512<double> a = Vector512.Create(A), s = Vector512.Create(S), m = Vector512.Create(M), t = Vector512.Create(T), d = Vector512.Create(D);
            Vector512<double> b = Vector512.Create(B), u = Vector512.Create(U), c = Vector512.Create(C);
            for (; plane.Length >= 16; plane = plane[16..])
            {
                (Vector512<double> x, Vector512<double> y) = Vector512.Widen(Vector512.Create<float>(plane));
                x = c * (b * (((a * x + s) * m + t) / d) + u);
                y = c * (b * (((a * y + s) * m + t) / d) + u);
                Vector512.Narrow(x, y).CopyTo(plane);
            }
        }
    }
}
