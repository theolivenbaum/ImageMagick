namespace MagickSharp.Operators.Fx;

/// <summary>Runs an expression pixel by pixel (ExecuteRPN). Symbols keep their value between calls, as in the original.</summary>
internal sealed class FxMachine(FxExpression expression, MagickSettings settings)
{
    /// <summary>Loops that never end would hang the process; the original relies on its time limit.</summary>
    private const long MaxJumps = 1L << 32;

    private readonly double[] _stack = new double[Math.Max(100, expression.Elements.Length + 1)];
    private readonly double[] _symbols = new double[expression.SymbolCount];
    private FilterRandom? _random;

    public void Row(int y, int from, int to, Span<float> output, bool[] update)
    {
        Image image = expression.Images[expression.ImageIndex];
        int n = image.Channels, alpha = image.AlphaIndex;
        for (int x = from; x < to; x++)
            for (int c = 0; c < n; c++)
                if (update[c]) output[x * n + c] = Quantum.FromDouble(Quantum.Range * Run(c == alpha ? FxChannel.Alpha : c, x, y));
    }

    /// <summary>A row of an image with meta channels, which are evaluated after the others of a pixel.</summary>
    public void RowWithMeta(int y, Image result, bool[] update)
    {
        int n = result.Channels;
        Span<float> output = result.MutableRow(y);
        for (int x = 0; x < result.Width; x++)
        {
            Row(y, x, x + 1, output, update);
            for (int m = 0; m < result.MetaChannels; m++)
                if (result.UpdatesMeta(m)) result.MutableMetaRow(m, y)[x] = Quantum.FromDouble(Quantum.Range * Run(FxChannel.Meta + m, x, y));
        }
    }

    public double Run(int channel, int x, int y)
    {
        FxExpression fx = expression;
        ReadOnlySpan<FxElement> elements = fx.Elements;
        Span<double> stack = _stack, symbols = _symbols;
        int current = fx.ImageIndex, used = 0;
        Image image = fx.Images[current];
        scoped ReadOnlySpan<float> pixel;
        Span<float> outside = stackalloc float[5];
        if ((uint)x < (uint)image.Width && (uint)y < (uint)image.Height) pixel = image.Row(y).Slice(x * image.Channels, image.Channels);
        else
        {
            VirtualPixels.CopyPixel(image, x, y, outside);
            pixel = outside;
        }
        double a = 0, b = 0, c = 0, d = 0, e = 0;
        long jumps = 0;
        for (int i = 0; i < elements.Length; i++)
        {
            ref readonly FxElement s = ref elements[i];
            if (used < s.Arguments) throw new MagickException($"fx: value stack underflow at {i}");
            switch (s.Arguments)
            {
                case 1: a = stack[--used]; break;
                case 2:
                    b = stack[--used];
                    a = stack[--used];
                    break;
                case 3:
                    c = stack[--used];
                    b = stack[--used];
                    a = stack[--used];
                    break;
                case 5:
                    e = stack[--used];
                    d = stack[--used];
                    c = stack[--used];
                    b = stack[--used];
                    a = stack[--used];
                    break;
            }
            switch (s.Op)
            {
                case FxOp.Null: a = s.Color is null ? s.Value : s.Color[channel < s.Color.Length ? channel : 0]; break;
                case FxOp.Add: a += b; break;
                case FxOp.Subtract: a -= b; break;
                case FxOp.Multiply: a *= b; break;
                case FxOp.Divide: a = FxArithmetic.Divide(a, b); break;
                case FxOp.Less: a = a < b ? 1.0 : 0.0; break;
                case FxOp.Greater: a = a > b ? 1.0 : 0.0; break;
                case FxOp.AddEq: a = symbols[s.Index] += a; break;
                case FxOp.SubtractEq: a = symbols[s.Index] -= a; break;
                case FxOp.MultiplyEq: a = symbols[s.Index] *= a; break;
                case FxOp.DivideEq: a = symbols[s.Index] = FxArithmetic.Divide(symbols[s.Index], a); break;
                case FxOp.PlusPlus: a = symbols[s.Index]++; break;
                case FxOp.SubSub: a = symbols[s.Index]--; break;
                case FxOp.CopyFrom: a = symbols[s.Index]; break;
                case FxOp.CopyTo: symbols[s.Index] = a; break;
                case FxOp.ClearStack: used = 0; break;
                case FxOp.Goto: i = s.Index - 1; break;
                case FxOp.GotoCheck:
                    i = s.Index - 1;
                    if (++jumps > MaxJumps) throw new MagickException("fx: loop does not end");
                    if ((jumps & 0xffff) == 0) Cancellation.Check();
                    break;
                case FxOp.IfZeroGoto:
                    if (Math.Abs(a) < Quantum.Epsilon) i = s.Index - 1;
                    break;
                case FxOp.CoordI: a = x; break;
                case FxOp.CoordJ: a = y; break;
                case FxOp.Red or FxOp.Cyan: a = Quantum.Scale * pixel[0]; break;
                case FxOp.Green or FxOp.Magenta: a = Quantum.Scale * pixel[image.IsGray ? 0 : 1]; break;
                case FxOp.Blue or FxOp.Yellow: a = Quantum.Scale * pixel[image.IsGray ? 0 : 2]; break;
                case FxOp.Black: a = image.ColorChannels == 4 ? Quantum.Scale * pixel[3] : 0.0; break;
                case FxOp.Alpha or FxOp.Opacity: a = image.HasAlpha ? Quantum.Scale * pixel[image.AlphaIndex] : 1.0; break;
                case FxOp.Luma or FxOp.Luminance:
                {
                    int g = image.IsGray ? 0 : 1;
                    a = Quantum.Scale * (0.212656 * pixel[0] + 0.715158 * pixel[g] + 0.072186 * pixel[2 * g]);
                    break;
                }
                case FxOp.Hue: a = Hsl(FxChannel.Hue, image, pixel); break;
                case FxOp.Saturation: a = Hsl(FxChannel.Saturation, image, pixel); break;
                case FxOp.Lightness: a = Hsl(FxChannel.Lightness, image, pixel); break;
                case FxOp.Intensity: a = Intensity(image, x, y); break;
                case FxOp.Channel:
                    a = channel switch { 0 => a, 1 => b, 2 => c, 3 => d, 4 => e, _ => 0.0 };
                    break;
                case FxOp.Rand: a = (_random ??= StartRandom()).Next(); break;
                case FxOp.MagickTime: a = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds; break;
                case FxOp.Debug: Console.Error.WriteLine($"{image.Attributes.FileName}[{x},{y}].[{channel}]: {s.Text}={a:G6}"); break;
                case FxOp.U: a = Reference(s, ImageNumber(a), channel, x, y); break;
                case FxOp.U0: a = Reference(s, 0, channel, x, y); break;
                case FxOp.V: a = Reference(s, 1, channel, x, y); break;
                case FxOp.S: a = Reference(s, current, channel, x, y); break;
                case FxOp.UP: a = Position(s, ImageNumber(a), channel, b, c, x, y); break;
                case FxOp.VP: a = Position(s, 1, channel, a, b, x, y); break;
                case FxOp.P or FxOp.SP: a = Position(s, current, channel, a, b, x, y); break;
                default:
                    a = FxTables.IsAttribute(s.Op) ? fx.Attribute(s.Op, current, FxExpression.AttributeChannel(s.Channel, channel))
                        : FxArithmetic.Evaluate(s.Op, a, b);
                    break;
            }
            if (!s.Push) continue;
            if (used >= stack.Length) throw new MagickException($"fx: value stack overflow at {i}");
            stack[used++] = a;
        }
        if (used > 0) a = stack[--used];
        return used == 0 ? a : throw new MagickException("fx: value stack not empty");
    }

    /// <summary>The original warms its generator up with 20 values.</summary>
    private FilterRandom StartRandom()
    {
        FilterRandom random = FilterRandom.FromSettings(settings);
        random.Skip(21);
        return random;
    }

    private int ImageNumber(double value)
    {
        int count = expression.Images.Length;
        double i = Math.Floor(value + 0.5);
        if (i < 0) i += count;
        return i >= 0 && i < count ? (int)i : throw new MagickException($"fx: image {value} is not in the list of {count}");
    }

    private static double Hsl(int component, Image image, ReadOnlySpan<float> pixel)
    {
        int g = image.IsGray ? 0 : 1;
        return FxArithmetic.Hsl(component, Quantum.Scale * pixel[0], Quantum.Scale * pixel[g], Quantum.Scale * pixel[2 * g]);
    }

    private static double Intensity(Image image, double x, double y)
    {
        Span<double> sample = stackalloc double[5];
        Span<float> pixel = stackalloc float[5];
        Interpolation.Sample(image, image.Attributes.Interpolate, x, y, sample);
        for (int c = 0; c < image.Channels; c++) pixel[c] = Quantum.FromDouble(sample[c]);
        FilterIntensity.Row(pixel[..image.Channels], image.Channels, image.ColorChannels, image.Colorspace, image.Attributes.Intensity,
            sample[..1], image.HasHiddenChannels);
        return Quantum.Scale * sample[0];
    }

    /// <summary>u, v or s with an optional channel or attribute.</summary>
    private double Reference(in FxElement s, int index, int channel, int x, int y)
    {
        if (s.Attribute != FxOp.AttributeEnd)
            return expression.Attribute(s.Attribute, index, FxExpression.AttributeChannel(s.Channel, channel));
        Image image = expression.Images[index];
        if (s.Channel == FxChannel.Intensity) return Intensity(image, x, y);
        int which = FxExpression.PixelChannel(s.Channel, channel);
        if (which >= FxChannel.Meta)
        {
            if (expression.Plane(index, which) is { } plane) image = plane;
            which = 0;
        }
        Span<float> outside = stackalloc float[5];
        scoped ReadOnlySpan<float> pixel = outside;
        if ((uint)x < (uint)image.Width && (uint)y < (uint)image.Height) pixel = image.Row(y).Slice(x * image.Channels, image.Channels);
        else VirtualPixels.CopyPixel(image, x, y, outside);
        return FxChannel.IsHsl(s.Channel) ? Hsl(s.Channel, image, pixel)
            : Quantum.Scale * pixel[FxExpression.Offset(image, which)];
    }

    /// <summary>u.p, v.p, s.p or p: a pixel at another place.</summary>
    private double Position(in FxElement s, int index, int channel, double px, double py, int x, int y)
    {
        Image image = expression.Images[index];
        if (s.Relative) (px, py) = (x + px, y + py);
        if (s.Channel == FxChannel.Intensity) return Intensity(image, px, py);
        if (FxChannel.IsHsl(s.Channel))
            return FxArithmetic.Hsl(s.Channel, Sample(image, 0, px, py), Sample(image, 1, px, py), Sample(image, 2, px, py));
        int which = FxExpression.PixelChannel(s.Channel, channel);
        if (which < FxChannel.Meta) return Sample(image, which, px, py);
        if (expression.Plane(index, which) is not { } plane) return 0.0;
        Span<double> sample = stackalloc double[5];
        Interpolation.Sample(plane, ChannelMethod(image), px, py, sample, image.HasAlpha && image.UpdatesMeta(which - FxChannel.Meta));
        return Quantum.Scale * sample[0];
    }

    /// <summary>InterpolatePixelChannel() does not know "Background".</summary>
    internal static InterpolateMethod ChannelMethod(Image image)
        => image.Attributes.Interpolate is var m && m == InterpolateMethod.Background ? InterpolateMethod.Bilinear : m;

    /// <summary>InterpolatePixelChannel(), scaled to 0..1.</summary>
    public static double Sample(Image image, int channel, double x, double y)
    {
        if (!FxExpression.HasChannel(image, channel)) return channel == FxChannel.Alpha ? 1.0 : 0.0;
        Span<double> sample = stackalloc double[5];
        Interpolation.Sample(image, ChannelMethod(image), x, y, sample, FxExpression.IsWeighted(image, channel));
        return Quantum.Scale * sample[FxExpression.Offset(image, channel)];
    }
}
