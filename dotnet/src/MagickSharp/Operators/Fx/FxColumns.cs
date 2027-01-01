using System.Buffers;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using F = System.Runtime.Intrinsics.Vector512<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators.Fx;

/// <summary>
/// Computes a plan for runs of pixels, one operation at a time over a whole run. When a run divides by zero anywhere it is
/// repeated pixel by pixel, which raises the error only if the division was really needed.
/// </summary>
internal sealed class FxColumns : IDisposable
{
    private const int Run = 512;

    private readonly FxExpression _expression;
    private readonly FxPlan _plan;
    private readonly FxMachine _machine;
    private readonly bool[] _update;
    private readonly double[] _columns, _scalars, _spare;
    private readonly float[] _pixels, _planes;

    public FxColumns(FxExpression expression, FxPlan plan, FxMachine machine, bool[] update)
    {
        (_expression, _plan, _machine, _update) = (expression, plan, machine, update);
        _columns = ArrayPool<double>.Shared.Rent(Math.Max(plan.RegisterCount, 1) * Run);
        _scalars = ArrayPool<double>.Shared.Rent(plan.Nodes.Length);
        _spare = ArrayPool<double>.Shared.Rent(Run * 3);
        _pixels = ArrayPool<float>.Shared.Rent(Run * 5);
        _planes = ArrayPool<float>.Shared.Rent(Run * 5);
    }

    public void Dispose()
    {
        ArrayPool<double>.Shared.Return(_columns);
        ArrayPool<double>.Shared.Return(_scalars);
        ArrayPool<double>.Shared.Return(_spare);
        ArrayPool<float>.Shared.Return(_pixels);
        ArrayPool<float>.Shared.Return(_planes);
    }

    private Span<double> Column(int node, int count) => _columns.AsSpan(_plan.Registers[node] * Run, count);

    /// <summary>A node as a column, also when it has one value for the row.</summary>
    private ReadOnlySpan<double> Values(int node, int count, int spare)
    {
        if (!_plan.Uniform[node]) return Column(node, count);
        Span<double> d = _spare.AsSpan(spare * Run, count);
        d.Fill(_scalars[node]);
        return d;
    }

    /// <summary>Writes the updated channels of a row.</summary>
    public void Row(int y, Span<float> output)
    {
        int width = _expression.Images[_expression.ImageIndex].Width;
        int channels = output.Length / width;
        if (!Scalars(y))
        {
            _machine.Row(y, 0, width, output, _update);
            return;
        }
        for (int x = 0; x < width; x += Run)
        {
            int count = Math.Min(Run, width - x);
            if (Columns(x, y, count)) Store(output.Slice(x * channels, count * channels), channels, count);
            else _machine.Row(y, x, x + count, output, _update);
        }
    }

    /// <summary>Values that hold for the row.</summary>
    private bool Scalars(int y)
    {
        FxNode[] nodes = _plan.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (!_plan.Uniform[i]) continue;
            ref readonly FxNode n = ref nodes[i];
            switch (n.Kind)
            {
                case FxNodeKind.Constant: _scalars[i] = n.Value; break;
                case FxNodeKind.Y: _scalars[i] = y; break;
                case FxNodeKind.Select: _scalars[i] = Math.Abs(_scalars[n.A]) < Quantum.Epsilon ? _scalars[n.C] : _scalars[n.B]; break;
                default:
                    double b = n.B < 0 ? 0.0 : _scalars[n.B];
                    if (n.Op == FxOp.Divide && Math.Abs(b) < Quantum.Epsilon) return false;
                    _scalars[i] = FxArithmetic.Evaluate(n.Op, _scalars[n.A], b);
                    break;
            }
        }
        return true;
    }

    private bool Columns(int x, int y, int count)
    {
        FxNode[] nodes = _plan.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            if (_plan.Registers[i] < 0) continue;
            ref readonly FxNode n = ref nodes[i];
            Span<double> d = Column(i, count);
            switch (n.Kind)
            {
                case FxNodeKind.X:
                    for (int k = 0; k < d.Length; k++) d[k] = x + k;
                    break;
                case FxNodeKind.Load:
                    if (_plan.Groups[i] is { } loads) Load(loads, x, y, count);
                    break;
                case FxNodeKind.LoadIntensity: Intensity(n, x, y, d); break;
                case FxNodeKind.Sample:
                    if (_plan.Groups[i] is { } samples) Sample(samples, count);
                    break;
                case FxNodeKind.SampleIntensity: SampleIntensity(n, d); break;
                case FxNodeKind.Pure:
                    if (!Pure(n, d)) return false;
                    break;
                case FxNodeKind.Hsl: Hsl(n.Channel, Values(n.A, count, 0), Values(n.B, count, 1), Values(n.C, count, 2), d); break;
                case FxNodeKind.Luma: Luma(Values(n.A, count, 0), Values(n.B, count, 1), Values(n.C, count, 2), d); break;
                case FxNodeKind.Select: Select(Values(n.A, count, 0), Values(n.B, count, 1), Values(n.C, count, 2), d); break;
            }
        }
        return true;
    }

    /// <summary>Pixels [x, x + count) of a row, any of which may lie outside.</summary>
    private ReadOnlySpan<float> Pixels(Image image, int x, int y, int count)
    {
        if ((uint)y < (uint)image.Height && x >= 0 && x <= image.Width - count) return image.Row(y).Slice(x * image.Channels, count * image.Channels);
        VirtualPixels.CopyRow(image, x, y, count, _pixels);
        return _pixels.AsSpan(0, count * image.Channels);
    }

    private void Load(int[] members, int x, int y, int count)
    {
        ref readonly FxNode first = ref _plan.Nodes[members[0]];
        Image image = _expression.Images[first.Image];
        ReadOnlySpan<float> s = Pixels(image, x + first.Dx, y + first.Dy, count);
        foreach (int m in members)
        {
            ref readonly FxNode n = ref _plan.Nodes[m];
            Span<double> d = Column(m, count);
            switch (image.Channels)
            {
                case 1: LoadPlane<GrayLayout>(s, n.Channel, d); break;
                case 2: LoadPlane<GrayAlphaLayout>(s, n.Channel, d); break;
                case 3: LoadPlane<RgbLayout>(s, n.Channel, d); break;
                case 4: LoadPlane<RgbAlphaLayout>(s, n.Channel, d); break;
                default: LoadPlane<CmykAlphaLayout>(s, n.Channel, d); break;
            }
            if (!n.Weighted) continue;
            // Interpolating at a pixel centre still multiplies by alpha and divides again: transparent colours become black.
            for (int k = 0, i = image.AlphaIndex; k < d.Length && i < s.Length; k++, i += image.Channels)
            {
                double alpha = Quantum.Scale * s[i];
                if (alpha < Quantum.Epsilon) d[k] = Quantum.SafeReciprocal(alpha) * (alpha * d[k]);
            }
        }
    }

    private static void LoadPlane<TLayout>(ReadOnlySpan<float> s, int channel, Span<double> d) where TLayout : struct, IPixelLayout
    {
        int n = PixelLanes.Count<TLayout>(), step = n * PixelLanes.Pixels;
        V scale = Vector512.Create(Quantum.Scale);
        while (s.Length >= step && d.Length >= PixelLanes.Pixels)
        {
            PixelLanes.Load<TLayout>(s, out F c0, out F c1, out F c2, out F c3, out F c4);
            (V a, V b) = Vector512.Widen(channel switch { 0 => c0, 1 => c1, 2 => c2, 3 => c3, _ => c4 });
            (a * scale).CopyTo(d);
            (b * scale).CopyTo(d[V.Count..]);
            s = s[step..];
            d = d[PixelLanes.Pixels..];
        }
        for (int k = 0, i = channel; k < d.Length && i < s.Length; k++, i += n) d[k] = s[i] * Quantum.Scale;
    }

    private void Intensity(in FxNode n, int x, int y, Span<double> d)
    {
        Image image = _expression.Images[n.Image];
        ReadOnlySpan<float> s = Pixels(image, x + n.Dx, y + n.Dy, d.Length);
        if (image.HasAlpha)
        {
            int ch = image.Channels, cc = image.ColorChannels;
            Span<float> t = _pixels.AsSpan(0, s.Length);
            s.CopyTo(t);
            for (int i = 0; i + cc < t.Length; i += ch)
            {
                double alpha = Quantum.Scale * t[i + cc];
                if (alpha >= Quantum.Epsilon) continue;
                foreach (ref float v in t.Slice(i, cc)) v = Quantum.FromDouble(Quantum.SafeReciprocal(alpha) * (alpha * v));
            }
            s = t;
        }
        Intensity(image, s, d);
    }

    private static void Intensity(Image image, ReadOnlySpan<float> pixels, Span<double> d)
    {
        FilterIntensity.Row(pixels, image.Channels, image.ColorChannels, image.Colorspace, image.Attributes.Intensity, d, image.HasHiddenChannels);
        TensorPrimitives.Multiply(d, Quantum.Scale, d);
    }

    private void Sample(int[] members, int count)
    {
        ref readonly FxNode first = ref _plan.Nodes[members[0]];
        Image image = _expression.Images[first.Image];
        InterpolateMethod method = FxMachine.ChannelMethod(image);
        ReadOnlySpan<double> px = Values(first.A, count, 0), py = Values(first.B, count, 1);
        bool weighted = false, plain = false;
        foreach (int m in members)
        {
            weighted |= _plan.Nodes[m].Weighted;
            plain |= !_plan.Nodes[m].Weighted;
        }
        if (!image.HasAlpha && method is InterpolateMethod.Undefined or InterpolateMethod.Bilinear)
        {
            foreach (int m in members) Bilinear(image, _plan.Nodes[m].Channel, px, py, Column(m, count));
            return;
        }
        Span<double> a = stackalloc double[5], b = stackalloc double[5];
        for (int k = 0; k < count; k++)
        {
            double x = px[k], y = py[k];
            if (weighted) Interpolation.Sample(image, method, x, y, a);
            if (plain) Interpolation.Sample(image, method, x, y, b, weightByAlpha: false);
            foreach (int m in members)
            {
                ref readonly FxNode n = ref _plan.Nodes[m];
                Column(m, count)[k] = Quantum.Scale * (n.Weighted ? a : b)[n.Channel];
            }
        }
    }

    /// <summary>One channel of an image without alpha.</summary>
    private static void Bilinear(Image image, int channel, ReadOnlySpan<double> px, ReadOnlySpan<double> py, Span<double> d)
    {
        ReadOnlySpan<float> s = image.Pixels;
        int n = image.Channels, stride = image.Stride;
        Span<double> t = stackalloc double[5];
        px = px[..d.Length];
        py = py[..d.Length];
        for (int k = 0; k < d.Length; k++)
        {
            double x = px[k], y = py[k], left = Math.Floor(x), top = Math.Floor(y);
            if (!(left >= 0 && top >= 0 && left < image.Width - 1 && top < image.Height - 1))
            {
                Interpolation.Sample(image, InterpolateMethod.Bilinear, x, y, t, weightByAlpha: false);
                d[k] = Quantum.Scale * t[channel];
                continue;
            }
            int i = (int)top * stride + (int)left * n + channel;
            double dx = x - left, dy = y - top, ex = 1.0 - dx, ey = 1.0 - dy;
            d[k] = Quantum.Scale * (ey * (ex * s[i] + dx * s[i + n]) + dy * (ex * s[i + stride] + dx * s[i + stride + n]));
        }
    }

    private void SampleIntensity(in FxNode n, Span<double> d)
    {
        Image image = _expression.Images[n.Image];
        ReadOnlySpan<double> px = Values(n.A, d.Length, 0), py = Values(n.B, d.Length, 1);
        Span<double> t = stackalloc double[5];
        int ch = image.Channels;
        for (int k = 0; k < d.Length; k++)
        {
            Interpolation.Sample(image, image.Attributes.Interpolate, px[k], py[k], t);
            for (int c = 0; c < ch; c++) _pixels[k * ch + c] = Quantum.FromDouble(t[c]);
        }
        Intensity(image, _pixels.AsSpan(0, d.Length * ch), d);
    }

    private bool Pure(in FxNode n, Span<double> d)
    {
        int count = d.Length;
        if (n.B < 0)
        {
            Unary(n.Op, Column(n.A, count), d);
            return true;
        }
        if (_plan.Uniform[n.B])
        {
            double b = _scalars[n.B];
            if (n.Op == FxOp.Divide && Math.Abs(b) < Quantum.Epsilon) return false;
            ReadOnlySpan<double> a = Column(n.A, count);
            switch (n.Op)
            {
                case FxOp.Add: TensorPrimitives.Add(a, b, d); return true;
                case FxOp.Subtract: TensorPrimitives.Subtract(a, b, d); return true;
                case FxOp.Multiply: TensorPrimitives.Multiply(a, b, d); return true;
                case FxOp.Divide: TensorPrimitives.Divide(a, b, d); return true;
            }
        }
        else if (_plan.Uniform[n.A])
        {
            double a = _scalars[n.A];
            ReadOnlySpan<double> b = Column(n.B, count);
            switch (n.Op)
            {
                case FxOp.Add: TensorPrimitives.Add(b, a, d); return true;
                case FxOp.Subtract: TensorPrimitives.Subtract(a, b, d); return true;
                case FxOp.Multiply: TensorPrimitives.Multiply(b, a, d); return true;
            }
        }
        ReadOnlySpan<double> p = Values(n.A, count, 0), q = Values(n.B, count, 1);
        if (n.Op == FxOp.Divide && AnyZero(q)) return false;
        Binary(n.Op, p, q, d);
        return true;
    }

    private static bool AnyZero(ReadOnlySpan<double> s)
    {
        V epsilon = Vector512.Create(Quantum.Epsilon);
        while (s.Length >= V.Count)
        {
            if (Vector512.LessThanAny(Vector512.Abs(Vector512.Create(s)), epsilon)) return true;
            s = s[V.Count..];
        }
        foreach (double v in s) if (Math.Abs(v) < Quantum.Epsilon) return true;
        return false;
    }

    private static void Unary(FxOp op, ReadOnlySpan<double> a, Span<double> d)
    {
        switch (op)
        {
            case FxOp.UnaryMinus: TensorPrimitives.Negate(a, d); break;
            case FxOp.Abs: TensorPrimitives.Abs(a, d); break;
            case FxOp.Sqrt: TensorPrimitives.Sqrt(a, d); break;
            case FxOp.Sin: TensorPrimitives.Sin(a, d); break;
            case FxOp.Cos: TensorPrimitives.Cos(a, d); break;
            case FxOp.Tan: TensorPrimitives.Tan(a, d); break;
            case FxOp.Exp: TensorPrimitives.Exp(a, d); break;
            case FxOp.Ln: TensorPrimitives.Log(a, d); break;
            case FxOp.Log2: TensorPrimitives.Log2(a, d); break;
            case FxOp.Log: TensorPrimitives.Log10(a, d); break;
            case FxOp.Tanh: TensorPrimitives.Tanh(a, d); break;
            case FxOp.Sinh: TensorPrimitives.Sinh(a, d); break;
            case FxOp.Cosh: TensorPrimitives.Cosh(a, d); break;
            case FxOp.Atan: TensorPrimitives.Atan(a, d); break;
            case FxOp.Asin: TensorPrimitives.Asin(a, d); break;
            case FxOp.Acos: TensorPrimitives.Acos(a, d); break;
            case FxOp.Floor or FxOp.Int: TensorPrimitives.Floor(a, d); break;
            case FxOp.Ceil: TensorPrimitives.Ceiling(a, d); break;
            case FxOp.Trunc: TensorPrimitives.Truncate(a, d); break;
            case FxOp.Round: Map<RoundOp>(a, a, d); break;
            case FxOp.Clamp: Map<ClampOp>(a, a, d); break;
            case FxOp.LogicalNot: Map<LogicalNotOp>(a, a, d); break;
            case FxOp.Not: Map<NotOp>(a, a, d); break;
            case FxOp.Sign: Map<SignOp>(a, a, d); break;
            case FxOp.Squish:
                TensorPrimitives.Negate(a, d);
                TensorPrimitives.Exp(d, d);
                Map<SquishOp>(d, d, d);
                break;
            case FxOp.Gauss:
                Map<GaussOp>(a, a, d);
                TensorPrimitives.Exp(d, d);
                TensorPrimitives.Divide(d, Math.Sqrt(2.0 * Math.PI), d);
                break;
            default:
                for (int k = 0; k < d.Length; k++) d[k] = FxArithmetic.Evaluate(op, a[k], 0.0);
                break;
        }
    }

    private static void Binary(FxOp op, ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> d)
    {
        switch (op)
        {
            case FxOp.Add: TensorPrimitives.Add(a, b, d); break;
            case FxOp.Subtract: TensorPrimitives.Subtract(a, b, d); break;
            case FxOp.Multiply: TensorPrimitives.Multiply(a, b, d); break;
            case FxOp.Divide: TensorPrimitives.Divide(a, b, d); break;
            case FxOp.Pow or FxOp.Power: TensorPrimitives.Pow(a, b, d); break;
            case FxOp.Atan2: TensorPrimitives.Atan2(a, b, d); break;
            case FxOp.Max: Map<MaxOp>(a, b, d); break;
            case FxOp.Min: Map<MinOp>(a, b, d); break;
            case FxOp.Mod: Map<ModOp>(a, b, d); break;
            case FxOp.Drc: Map<DrcOp>(a, b, d); break;
            case FxOp.Eq: Map<EqOp>(a, b, d); break;
            case FxOp.NotEq: Map<NotEqOp>(a, b, d); break;
            case FxOp.Less: Map<LessOp>(a, b, d); break;
            case FxOp.LessEq: Map<LessEqOp>(a, b, d); break;
            case FxOp.Greater: Map<LessOp>(b, a, d); break;
            case FxOp.GreaterEq: Map<LessEqOp>(b, a, d); break;
            case FxOp.LogicalAnd: Map<AndOp>(a, b, d); break;
            case FxOp.LogicalOr: Map<OrOp>(a, b, d); break;
            default:
                for (int k = 0; k < d.Length; k++) d[k] = FxArithmetic.Evaluate(op, a[k], b[k]);
                break;
        }
    }

    private interface IOp { static abstract V Invoke(V a, V b); }

    private static V Truth(V mask) => mask & V.One;
    private static readonly V Epsilon = Vector512.Create(Quantum.Epsilon);

    private readonly struct RoundOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Vector512.Floor(a + Vector512.Create(0.5)); }
    private readonly struct ClampOp : IOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Invoke(V a, V b)
        {
            a = Vector512.ConditionalSelect(Vector512.LessThan(a, V.Zero), V.Zero, a);
            return Vector512.ConditionalSelect(Vector512.GreaterThan(a, V.One), V.One, a);
        }
    }
    private readonly struct LogicalNotOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.Equals(a, V.Zero)); }
    private readonly struct NotOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.LessThan(a, Epsilon)); }
    private readonly struct SignOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Vector512.ConditionalSelect(Vector512.LessThan(a, V.Zero), -V.One, V.One); }
    private readonly struct SquishOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => V.One / (V.One + a); }
    private readonly struct GaussOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => -a * a * 0.5; }
    private readonly struct MaxOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Vector512.ConditionalSelect(Vector512.GreaterThan(a, b), a, b); }
    private readonly struct MinOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Vector512.ConditionalSelect(Vector512.LessThan(a, b), a, b); }
    private readonly struct ModOp : IOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Invoke(V a, V b)
            => Vector512.ConditionalSelect(Vector512.LessThan(Vector512.Abs(b), Epsilon), V.Zero, a - Vector512.Floor(a / b) * b);
    }
    private readonly struct DrcOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => a / (b * (a - V.One) + V.One); }
    private readonly struct EqOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.LessThan(Vector512.Abs(a - b), Epsilon)); }
    private readonly struct NotEqOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.GreaterThanOrEqual(Vector512.Abs(a - b), Epsilon)); }
    private readonly struct LessOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.LessThan(a, b)); }
    private readonly struct LessEqOp : IOp { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Invoke(V a, V b) => Truth(Vector512.LessThanOrEqual(a, b)); }
    private readonly struct AndOp : IOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Invoke(V a, V b) => Vector512.AndNot(Truth(Vector512.GreaterThan(b, V.Zero)), Vector512.LessThanOrEqual(a, V.Zero));
    }
    private readonly struct OrOp : IOp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Invoke(V a, V b) => Truth(Vector512.GreaterThan(a, V.Zero) | Vector512.GreaterThan(b, V.Zero));
    }

    private static void Map<TOp>(ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> d) where TOp : struct, IOp
    {
        while (d.Length >= V.Count && a.Length >= V.Count && b.Length >= V.Count)
        {
            TOp.Invoke(Vector512.Create(a), Vector512.Create(b)).CopyTo(d);
            a = a[V.Count..];
            b = b[V.Count..];
            d = d[V.Count..];
        }
        for (int k = 0; k < d.Length; k++) d[k] = TOp.Invoke(Vector512.Create(a[k]), Vector512.Create(b[k])).ToScalar();
    }

    private static void Select(ReadOnlySpan<double> condition, ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> d)
    {
        V epsilon = Epsilon;
        while (d.Length >= V.Count && condition.Length >= V.Count && a.Length >= V.Count && b.Length >= V.Count)
        {
            V no = Vector512.LessThan(Vector512.Abs(Vector512.Create(condition)), epsilon);
            Vector512.ConditionalSelect(no, Vector512.Create(b), Vector512.Create(a)).CopyTo(d);
            condition = condition[V.Count..];
            a = a[V.Count..];
            b = b[V.Count..];
            d = d[V.Count..];
        }
        for (int k = 0; k < d.Length; k++) d[k] = Math.Abs(condition[k]) < Quantum.Epsilon ? b[k] : a[k];
    }

    private static void Luma(ReadOnlySpan<double> r, ReadOnlySpan<double> g, ReadOnlySpan<double> b, Span<double> d)
    {
        while (d.Length >= V.Count && r.Length >= V.Count && g.Length >= V.Count && b.Length >= V.Count)
        {
            (Vector512.Create(r) * 0.212656 + Vector512.Create(g) * 0.715158 + Vector512.Create(b) * 0.072186).CopyTo(d);
            r = r[V.Count..];
            g = g[V.Count..];
            b = b[V.Count..];
            d = d[V.Count..];
        }
        for (int k = 0; k < d.Length; k++) d[k] = 0.212656 * r[k] + 0.715158 * g[k] + 0.072186 * b[k];
    }

    /// <summary>MagickSafeReciprocal() for values that are not negative.</summary>
    private static V Reciprocal(V v) => Vector512.ConditionalSelect(Vector512.LessThan(v, Epsilon), Vector512.Create(1.0 / Quantum.Epsilon), V.One / v);

    private static void Hsl(int component, ReadOnlySpan<double> r, ReadOnlySpan<double> g, ReadOnlySpan<double> b, Span<double> d)
    {
        while (d.Length >= V.Count && r.Length >= V.Count && g.Length >= V.Count && b.Length >= V.Count)
        {
            V x = Vector512.Create(r), y = Vector512.Create(g), z = Vector512.Create(b);
            V max = Vector512.Max(x, Vector512.Max(y, z)), min = Vector512.Min(x, Vector512.Min(y, z)), c = max - min, l = (max + min) * 0.5;
            V v = l;
            if (component == FxChannel.Hue) v = ColorFormulas.HslHue(x, y, z, max, c);
            else if (component == FxChannel.Saturation)
            {
                V twice = l * 2.0;
                v = Vector512.ConditionalSelect(Vector512.LessThanOrEqual(l, Vector512.Create(0.5)), twice, Vector512.Create(2.0) - twice);
                v = Vector512.AndNot(c * Reciprocal(v), Vector512.LessThanOrEqual(c, V.Zero));
            }
            v.CopyTo(d);
            r = r[V.Count..];
            g = g[V.Count..];
            b = b[V.Count..];
            d = d[V.Count..];
        }
        for (int k = 0; k < d.Length; k++) d[k] = FxArithmetic.Hsl(component, r[k], g[k], b[k]);
    }

    /// <summary>Scales the results to quantum units and interleaves them.</summary>
    private void Store(Span<float> output, int channels, int count)
    {
        bool all = true;
        for (int c = 0; c < channels; c++)
        {
            if (!_update[c]) { all = false; continue; }
            int node = _plan.Outputs[c];
            Span<float> plane = _planes.AsSpan(c * Run, count);
            if (_plan.Uniform[node]) plane.Fill(Quantum.FromDouble(Quantum.Range * _scalars[node]));
            else ToFloat(Column(node, count), plane);
        }
        int done = 0;
        if (all)
            done = channels switch
            {
                1 => Interleave<GrayLayout>(output, count),
                2 => Interleave<GrayAlphaLayout>(output, count),
                3 => Interleave<RgbLayout>(output, count),
                4 => Interleave<RgbAlphaLayout>(output, count),
                _ => 0,
            };
        for (int c = 0; c < channels; c++)
        {
            if (!_update[c]) continue;
            ReadOnlySpan<float> plane = _planes.AsSpan(c * Run, count);
            for (int k = done, i = done * channels + c; k < plane.Length && i < output.Length; k++, i += channels) output[i] = plane[k];
        }
    }

    private static void ToFloat(ReadOnlySpan<double> s, Span<float> d)
    {
        V range = Vector512.Create((double)Quantum.Range);
        while (s.Length >= F.Count && d.Length >= F.Count)
        {
            F v = Vector512.Narrow(Vector512.Create(s) * range, Vector512.Create(s[V.Count..]) * range);
            (v & Vector512.Equals(v, v)).CopyTo(d);
            s = s[F.Count..];
            d = d[F.Count..];
        }
        for (int k = 0; k < d.Length; k++) d[k] = Quantum.FromDouble(Quantum.Range * s[k]);
    }

    private int Interleave<TLayout>(Span<float> output, int count) where TLayout : struct, IPixelLayout
    {
        int n = PixelLanes.Count<TLayout>(), k = 0;
        ReadOnlySpan<float> planes = _planes;
        for (; k + PixelLanes.Pixels <= count; k += PixelLanes.Pixels)
        {
            F c0 = Vector512.Create(planes[k..]);
            F c1 = n > 1 ? Vector512.Create(planes[(Run + k)..]) : c0, c2 = n > 2 ? Vector512.Create(planes[(2 * Run + k)..]) : c0;
            F c3 = n > 3 ? Vector512.Create(planes[(3 * Run + k)..]) : c0;
            PixelLanes.Store<TLayout>(output[(k * n)..], c0, c1, c2, c3, c0);
        }
        return k;
    }
}
