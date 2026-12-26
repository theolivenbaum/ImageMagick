namespace MagickSharp.Operators;

/// <summary>-cdl: ColorDecisionListImage() of MagickCore/enhance.c.</summary>
internal static class ColorDecisionList
{
    private const int Levels = 65535;

    /// <param name="text">What is in a file of type .cc: a ColorCorrection element within another one.</param>
    public static void Apply(Image image, byte[] text)
    {
        XmlTree tree = XmlTree.Parse(text);
        if (tree.Problem is { } problem) Session.Notify(problem);
        if (tree.Root?.Child("ColorCorrection") is not { } correction) return;
        double[] slope = [1, 1, 1], offset = [0, 0, 0], power = [1, 1, 1], saturation = [0];
        if (correction.Child("SOPNode") is { } node)
        {
            Read(node.Child("Slope"), slope);
            Read(node.Child("Offset"), offset);
            Read(node.Child("Power"), power);
        }
        Read(correction.Child("SATNode")?.Child("Saturation"), saturation);
        Apply(image, slope, offset, power, saturation[0]);
    }

    /// <summary>(slope * v + offset) ^ power for each channel, then the saturation.</summary>
    public static void Apply(Image image, double[] slope, double[] offset, double[] power, double saturation)
    {
        float[][] maps = new float[3][];
        RowParallel.For(3, Levels * 20L, c =>
        {
            float[] map = maps[c] = new float[Levels + 1];
            for (int i = 0; i < map.Length; i++) map[i] = Clip(Levels * Math.Pow(slope[c] * i / Levels + offset[c], power[c]));
        });
        bool palette = image.Attributes is { StorageClass: StorageClass.Pseudo, Colormap: not null } && !image.IsGray;
        Apply(image, maps[0], maps[1], maps[2], saturation, palette ? 1.0 : 0.0);
        if (image.Attributes is { StorageClass: StorageClass.Pseudo, Colormap: { } colormap })
        {
            // Another formula than for the pixels. The original then has other colours in the pixels than in the colormap, which
            // is the one that files are written from; here the pixels follow it.
            PixelColor[] changed = new PixelColor[colormap.Length];
            for (int i = 0; i < changed.Length; i++)
            {
                PixelColor c = colormap[i];
                double luma = Luma(c.Red, c.Green, c.Blue);
                changed[i] = c with
                {
                    Red = luma + saturation * maps[0][Level((float)c.Red)] - luma,
                    Green = luma + saturation * maps[1][Level((float)c.Green)] - luma,
                    Blue = luma + saturation * maps[2][Level((float)c.Blue)] - luma,
                };
            }
            image.Attributes.Colormap = changed;
        }
    }

    private static void Read(XmlTree.Node? node, double[] values)
    {
        if (node is null) return;
        string[] parts = node.Content.Split([' ', '\t', '\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(parts.Length, values.Length); i++) values[i] = OptionParser.Number(parts[i]);
    }

    private static void Apply(Image image, float[] red, float[] green, float[] blue, double saturation, double less)
    {
        int ch = image.Channels;
        bool gray = image.IsGray;
        RowParallel.ForRange(image.Height, image.Stride * 6L, (from, to) =>
        {
            ReadOnlySpan<float> r = red.AsSpan(0, Levels + 1), g = green.AsSpan(0, Levels + 1), b = blue.AsSpan(0, Levels + 1);
            for (int y = from; y < to; y++)
            {
                Span<float> d = image.MutableRow(y);
                if (gray)
                {
                    // The three channels are one, so that each step sees the result of the one before.
                    for (int i = 0; i < d.Length; i += ch)
                    {
                        double luma = Luma(d[i], d[i], d[i]);
                        d[i] = Mix(r[Level(d[i])]);
                        d[i] = Mix(g[Level(d[i])]);
                        d[i] = Mix(b[Level(d[i])]);

                        float Mix(float v) => (float)(luma + saturation * (v - luma));
                    }
                    continue;
                }
                for (; d.Length >= 3; d = d[Math.Min(ch, d.Length)..])
                {
                    double luma = Luma(d[0], d[1], d[2]), drop = luma * less, keep = luma - drop;
                    d[0] = (float)(luma + saturation * (r[Level(d[0])] - keep) - drop);
                    d[1] = (float)(luma + saturation * (g[Level(d[1])] - keep) - drop);
                    d[2] = (float)(luma + saturation * (b[Level(d[2])] - keep) - drop);
                }
            }
        });
    }

    private static double Luma(double r, double g, double b) => 0.21267 * r + 0.71526 * g + 0.07217 * b;

    /// <summary>ScaleMapToQuantum()</summary>
    private static float Clip(double v) => double.IsNaN(v) || v <= 0 ? 0 : v >= Levels ? (float)Quantum.Range : (float)v;

    /// <summary>ScaleQuantumToMap()</summary>
    private static int Level(float v) => v >= Levels ? Levels : v > 0 ? (int)(v + 0.5f) : 0;
}
