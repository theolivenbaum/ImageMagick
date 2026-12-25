namespace MagickSharp.Operators;

/// <summary>
/// The few CompositeImage() operators the filters need internally: same size, no offset, result clamped, alpha weighted
/// (composite.c). The full operator set belongs to the composite port.
/// </summary>
internal static class FilterComposite
{
    public enum Op { Difference, Lighten, Darken, Plus, ColorDodge }

    public static bool TryParse(string name, out Op op)
        => OptionParser.TryEnum(string.Equals(name, "Add", StringComparison.OrdinalIgnoreCase) ? "Plus" : name, out op);

    /// <summary>canvas = canvas op source, for the channels in the canvas's mask.</summary>
    public static void Apply(Image canvas, Image source, Op op)
    {
        if (canvas.Width != source.Width || canvas.Height != source.Height || canvas.ColorChannels != source.ColorChannels)
            throw new NotSupportedException("composite of images that differ in layout");
        bool sync = !(canvas.Attributes.Artifacts.TryGetValue("compose:sync", out string? s)
            && s.ToLowerInvariant() is not ("true" or "on" or "yes" or "1"));
        bool[] update = new bool[canvas.Channels];
        canvas.GetUpdateFlags(update);
        RowParallel.For(canvas.Height, canvas.Stride * 2, y =>
        {
            Span<float> d = canvas.MutableRow(y);
            ReadOnlySpan<float> p = source.Row(y);
            if (!canvas.HasAlpha && !source.HasAlpha && op is Op.Difference or Op.Lighten or Op.Darken or Op.Plus)
                Opaque(d, p, op, update);
            else Blend(d, p, canvas, source, op, update, sync);
        });
    }

    private static void Opaque(Span<float> d, ReadOnlySpan<float> s, Op op, ReadOnlySpan<bool> update)
    {
        for (int i = 0, c = 0; i < d.Length && i < s.Length; i++)
        {
            float a = s[i], b = d[i];
            float v = op switch
            {
                Op.Difference => MathF.Abs(Math.Clamp(a, 0f, Quantum.Range) - Math.Clamp(b, 0f, Quantum.Range)),
                Op.Lighten => a > b ? a : b,
                Op.Darken => a < b ? a : b,
                _ => a + b,
            };
            d[i] = !update[c] ? b : v > 0f ? MathF.Min(v, Quantum.Range) : 0f;
            if (++c == update.Length) c = 0;
        }
    }

    private static double Unity(double v) => !(v > 0.0) ? 0.0 : v > 1.0 ? 1.0 : v;

    private static void Blend(Span<float> row, ReadOnlySpan<float> source, Image canvas, Image other, Op op,
        ReadOnlySpan<bool> update, bool sync)
    {
        int ch = canvas.Channels, cc = canvas.ColorChannels, sch = other.Channels;
        for (; row.Length >= ch; row = row[ch..], source = source[sch..])
        {
            double sa = other.HasAlpha ? Quantum.Scale * source[cc] : 1.0, da = canvas.HasAlpha ? Quantum.Scale * row[cc] : 1.0;
            double alpha = op == Op.Plus ? Unity(sa + da) : Unity(sa + da - sa * da);
            double gamma = Quantum.SafeReciprocal(alpha);
            for (int c = 0; c < cc; c++)
            {
                if (!update[c]) continue;
                double sc = source[c], dc = row[c], v;
                double sca = Quantum.Scale * sa * sc, dca = Quantum.Scale * da * dc;
                double rest = sca * (1.0 - da) + dca * (1.0 - sa);
                switch (op)
                {
                    case Op.Difference:
                    {
                        if (!sync) { v = Math.Abs(sc - dc); break; }
                        double a = sa > 0.0 ? Unity(sca / sa) : 0.0, b = da > 0.0 ? Unity(dca / da) : 0.0;
                        v = Quantum.Range * gamma * Unity(sa * da * Math.Abs(a - b) + rest);
                        break;
                    }
                    case Op.Lighten:
                        v = !sync ? Math.Max(sc, dc) : Quantum.Range * gamma
                            * (sca * da > dca * sa ? sca + dca * (1.0 - sa) : dca + sca * (1.0 - da));
                        break;
                    case Op.Darken:
                        v = !sync ? Math.Min(sc, dc) : Quantum.Range * gamma
                            * (sca * da < dca * sa ? sca + dca * (1.0 - sa) : dca + sca * (1.0 - da));
                        break;
                    case Op.Plus:
                        v = sync ? Quantum.Range * (sca + dca) : sc + dc;
                        break;
                    default:
                    {
                        double a = sa > 0.0 ? Unity(sca / sa) : 0.0, b = da > 0.0 ? Unity(dca / da) : 0.0;
                        double dodge = a >= 1.0 ? 1.0 : b <= 0.0 ? 0.0 : Math.Min(1.0, b / (1.0 - a));
                        v = Quantum.Range * gamma * (sa * da * dodge + rest);
                        break;
                    }
                }
                row[c] = Quantum.ClampPixel(v);
            }
            if (canvas.HasAlpha && update[cc])
                row[cc] = Quantum.ClampPixel(Quantum.Range * (op == Op.Difference ? Math.Abs(sa - da) : alpha));
        }
    }
}
