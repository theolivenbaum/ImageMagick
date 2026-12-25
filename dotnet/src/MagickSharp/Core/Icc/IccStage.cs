using System.Runtime.Intrinsics;

namespace MagickSharp.Icc;

/// <summary>What a stage is, for finding neighbours that cancel out (the "Implements" signatures of cmsStage).</summary>
internal enum StageKind { Curves, Matrix, Clut, LabToXyz, XyzToLab, LabV2ToV4, LabV4ToV2,
    FloatToLab, LabToFloat, FloatToXyz, XyzToFloat }

/// <summary>
/// One step of a colour transform (cmsStage), run on blocks of samples in planes of <see cref="Block"/> each. Between steps
/// samples are single precision, as in the original.
/// </summary>
internal abstract class IccStage(StageKind kind, int inputs, int outputs)
{
    public const int Block = 256, MaxChannels = 16;

    public StageKind Kind { get; } = kind;
    public int Inputs { get; } = inputs;
    public int Outputs { get; } = outputs;

    /// <summary>Transforms <paramref name="count"/> samples of each plane, a multiple of 16.</summary>
    public abstract void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count);

    /// <summary>Builds tables that pay off for this many pixels.</summary>
    public virtual void Prepare(long pixels) { }

    protected static ReadOnlySpan<float> Plane(ReadOnlySpan<float> planes, int c, int count) => planes.Slice(c * Block, count);
    protected static Span<float> Plane(Span<float> planes, int c, int count) => planes.Slice(c * Block, count);
}

internal sealed class CurvesStage(ToneCurve[] curves) : IccStage(StageKind.Curves, curves.Length, curves.Length)
{
    public override void Prepare(long pixels)
    {
        if (pixels >= 1 << 15) foreach (ToneCurve c in curves) c.Expand();
    }

    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        for (int c = 0; c < curves.Length; c++) curves[c].Run(Plane(source, c, count), Plane(target, c, count), scratch[..count]);
    }
}

/// <summary>A matrix by rows, in double precision, with an optional offset.</summary>
internal sealed class MatrixStage(StageKind kind, int inputs, int outputs, double[] matrix, double[]? offset = null)
    : IccStage(kind, inputs, outputs)
{
    public double[] Matrix => matrix;
    public bool HasOffset => offset is not null;

    public static MatrixStage Square(in Matrix3 m, double[]? offset = null) => new(StageKind.Matrix, 3, 3, m.ToArray(), offset);

    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        for (int o = 0; o < Outputs; o++)
        {
            Span<float> d = Plane(target, o, count);
            Vector512<double> add = Vector512.Create(offset is null ? 0.0 : offset[o]);
            if (Inputs == 3)
            {
                ReadOnlySpan<float> x = Plane(source, 0, count), y = Plane(source, 1, count), z = Plane(source, 2, count);
                Vector512<double> a = Vector512.Create(matrix[3 * o]), b = Vector512.Create(matrix[3 * o + 1]), c = Vector512.Create(matrix[3 * o + 2]);
                for (int i = 0; i <= d.Length - 16; i += 16)
                {
                    (Vector512<double> x0, Vector512<double> x1) = Vector512.Widen(Vector512.Create(x.Slice(i, 16)));
                    (Vector512<double> y0, Vector512<double> y1) = Vector512.Widen(Vector512.Create(y.Slice(i, 16)));
                    (Vector512<double> z0, Vector512<double> z1) = Vector512.Widen(Vector512.Create(z.Slice(i, 16)));
                    Vector512.Narrow(x0 * a + y0 * b + z0 * c + add, x1 * a + y1 * b + z1 * c + add).CopyTo(d[i..]);
                }
            }
            else if (Inputs == 1)
            {
                ReadOnlySpan<float> x = Plane(source, 0, count);
                for (int i = 0; i < d.Length && i < x.Length; i++) d[i] = (float)(x[i] * matrix[o] + add[0]);
            }
            else
            {
                for (int i = 0; i < d.Length; i++)
                {
                    double sum = 0;
                    for (int c = 0; c < Inputs; c++) sum += source[c * Block + i] * matrix[o * Inputs + c];
                    d[i] = (float)(sum + add[0]);
                }
            }
        }
    }
}

/// <summary>EvaluateLab2XYZ(): the encoding of version 4 Lab to that of XYZ.</summary>
internal sealed class LabToXyzStage() : IccStage(StageKind.LabToXyz, 3, 3)
{
    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        ReadOnlySpan<float> l = Plane(source, 0, count), a = Plane(source, 1, count), b = Plane(source, 2, count);
        Span<float> x = Plane(target, 0, count), y = Plane(target, 1, count), z = Plane(target, 2, count);
        Vector512<double> hundred = Vector512.Create(100.0), range = Vector512.Create(255.0), half = Vector512.Create(128.0);
        for (int i = 0; i <= count - 16; i += 16)
        {
            (Vector512<double> l0, Vector512<double> l1) = Vector512.Widen(Vector512.Create(l.Slice(i, 16)));
            (Vector512<double> a0, Vector512<double> a1) = Vector512.Widen(Vector512.Create(a.Slice(i, 16)));
            (Vector512<double> b0, Vector512<double> b1) = Vector512.Widen(Vector512.Create(b.Slice(i, 16)));
            Vector512<double> y0 = (l0 * hundred + Vector512.Create(16.0)) / Vector512.Create(116.0);
            Vector512<double> y1 = (l1 * hundred + Vector512.Create(16.0)) / Vector512.Create(116.0);
            Vector512<double> x0 = y0 + Vector512.Create(0.002) * (a0 * range - half), x1 = y1 + Vector512.Create(0.002) * (a1 * range - half);
            Vector512<double> z0 = y0 - Vector512.Create(0.005) * (b0 * range - half), z1 = y1 - Vector512.Create(0.005) * (b1 * range - half);
            Vector512.Narrow(Cube(x0, Xyz.D50.X), Cube(x1, Xyz.D50.X)).CopyTo(x[i..]);
            Vector512.Narrow(Cube(y0, Xyz.D50.Y), Cube(y1, Xyz.D50.Y)).CopyTo(y[i..]);
            Vector512.Narrow(Cube(z0, Xyz.D50.Z), Cube(z1, Xyz.D50.Z)).CopyTo(z[i..]);
        }

        static Vector512<double> Cube(Vector512<double> t, double white)
        {
            Vector512<double> linear = Vector512.Create(108.0 / 841.0) * (t - Vector512.Create(16.0 / 116.0));
            Vector512<double> v = Vector512.ConditionalSelect(Vector512.LessThanOrEqual(t, Vector512.Create(24.0 / 116.0)), linear, t * t * t);
            return v * Vector512.Create(white) / Vector512.Create(IccPipeline.MaxXyz);
        }
    }
}

/// <summary>EvaluateXYZ2Lab()</summary>
internal sealed class XyzToLabStage() : IccStage(StageKind.XyzToLab, 3, 3)
{
    public override void Run(ReadOnlySpan<float> source, Span<float> target, Span<int> scratch, int count)
    {
        ReadOnlySpan<float> x = Plane(source, 0, count), y = Plane(source, 1, count), z = Plane(source, 2, count);
        Span<float> l = Plane(target, 0, count), a = Plane(target, 1, count), b = Plane(target, 2, count);
        Vector512<double> range = Vector512.Create(255.0), half = Vector512.Create(128.0);
        for (int i = 0; i <= count - 16; i += 16)
        {
            (Vector512<double> x0, Vector512<double> x1) = Vector512.Widen(Vector512.Create(x.Slice(i, 16)));
            (Vector512<double> y0, Vector512<double> y1) = Vector512.Widen(Vector512.Create(y.Slice(i, 16)));
            (Vector512<double> z0, Vector512<double> z1) = Vector512.Widen(Vector512.Create(z.Slice(i, 16)));
            (x0, x1) = (Root(x0, Xyz.D50.X), Root(x1, Xyz.D50.X));
            (y0, y1) = (Root(y0, Xyz.D50.Y), Root(y1, Xyz.D50.Y));
            (z0, z1) = (Root(z0, Xyz.D50.Z), Root(z1, Xyz.D50.Z));
            Vector512.Narrow(Light(y0), Light(y1)).CopyTo(l[i..]);
            Vector512.Narrow(Chroma(x0 - y0, 500.0), Chroma(x1 - y1, 500.0)).CopyTo(a[i..]);
            Vector512.Narrow(Chroma(y0 - z0, 200.0), Chroma(y1 - z1, 200.0)).CopyTo(b[i..]);
        }

        static Vector512<double> Light(Vector512<double> v) => (Vector512.Create(116.0) * v - Vector512.Create(16.0)) / Vector512.Create(100.0);
        Vector512<double> Chroma(Vector512<double> v, double k) => (Vector512.Create(k) * v + half) / range;

        static Vector512<double> Root(Vector512<double> v, double white)
        {
            Vector512<double> t = v * Vector512.Create(IccPipeline.MaxXyz) / Vector512.Create(white);
            Vector512<double> linear = Vector512.Create(841.0 / 108.0) * t + Vector512.Create(16.0 / 116.0);
            Vector512<double> small = Vector512.LessThanOrEqual(t, Vector512.Create(24.0 / 116.0 * (24.0 / 116.0) * (24.0 / 116.0)));
            return Vector512.ConditionalSelect(small, linear, CubeRoot(t));
        }

        // Only for positive normal numbers: a guess from a third of the exponent, then Halley steps, each tripling the digits.
        static Vector512<double> CubeRoot(Vector512<double> t)
        {
            Vector512<double> bits = Vector512.ConvertToDouble(t.AsInt64()) * Vector512.Create(1.0 / 3.0) + Vector512.Create((double)0x2A9F7893782DA1CE);
            Vector512<double> r = Vector512.ConvertToInt64(bits).AsDouble();
            for (int i = 0; i < 3; i++)
            {
                Vector512<double> cube = r * r * r;
                r *= (cube + t + t) / (cube + cube + t);
            }
            return r;
        }
    }
}
