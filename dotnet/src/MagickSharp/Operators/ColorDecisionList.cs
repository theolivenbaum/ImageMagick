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
        if (!Colormaps.Apply(image, map => ApplyToColormap(map, maps, saturation), null, syncs: true))
            Apply(image, maps[0], maps[1], maps[2], saturation);
    }

    /// <summary>Another formula than for pixels.</summary>
    private static void ApplyToColormap(Image map, float[][] maps, double saturation)
    {
        Span<float> row = map.MutableRow(0);
        for (; row.Length >= map.Channels; row = row[map.Channels..])
        {
            // A gray image ends up with blue, which comes last.
            int green = map.IsGray ? 0 : 1, blue = map.IsGray ? 0 : 2;
            double luma = Luma(row[0], row[green], row[blue]);
            if (!map.IsGray)
            {
                row[0] = (float)(luma + saturation * maps[0][Level(row[0])] - luma);
                row[1] = (float)(luma + saturation * maps[1][Level(row[1])] - luma);
            }
            row[blue] = (float)(luma + saturation * maps[2][Level(row[blue])] - luma);
        }
    }

    private static void Read(XmlTree.Node? node, double[] values)
    {
        if (node is null) return;
        string[] parts = node.Content.Split([' ', '\t', '\n', '\r', ','], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(parts.Length, values.Length); i++) values[i] = OptionParser.Number(parts[i]);
    }

    private static void Apply(Image image, float[] red, float[] green, float[] blue, double saturation)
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
                    double luma = Luma(d[0], d[1], d[2]);
                    d[0] = (float)(luma + saturation * (r[Level(d[0])] - luma));
                    d[1] = (float)(luma + saturation * (g[Level(d[1])] - luma));
                    d[2] = (float)(luma + saturation * (b[Level(d[2])] - luma));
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
