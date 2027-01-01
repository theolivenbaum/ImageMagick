using System.Buffers;

namespace MagickSharp.Icc;

/// <summary>A chain of stages between two colour spaces (cmsPipeline), and how profiles are linked into one (cmscnvrt.c).</summary>
internal sealed class IccPipeline
{
    /// <summary>The largest XYZ value 1.15 fixed point holds; samples of XYZ are relative to it.</summary>
    public const double MaxXyz = 1.0 + 32767.0 / 32768.0;

    private static readonly double[] V2ToV4 = Matrix3.Identity.Scale(65535.0 / 65280.0).ToArray();
    private static readonly double[] V4ToV2 = Matrix3.Identity.Scale(65280.0 / 65535.0).ToArray();

    private readonly List<IccStage> _stages = [];

    public IccSpace Input { get; private init; }
    public IccSpace Output { get; private init; }

    /// <summary>
    /// _cmsDefaultICCintents() with the optimisations that apply to floating-point transforms. <paramref name="steps"/> are
    /// the profiles in order; null stands for a Lab profile, to look at colours before or after the others.
    /// </summary>
    public static IccPipeline Link(ReadOnlySpan<(IccProfile? Profile, IccIntent Intent)> steps, bool blackPointCompensation)
    {
        IccSpace input = steps[0].Profile?.Space ?? IccSpace.Lab, current = input;
        List<IccStage> stages = [];
        for (int i = 0; i < steps.Length; i++)
        {
            (IccProfile? profile, IccIntent intent) = steps[i];
            if (profile is null)
            {
                Connect(stages, current, IccSpace.Lab, Matrix3.Identity, default);
                current = IccSpace.Lab;
                continue;
            }
            // Their input is an index into the list of colours, which no image has: the original fails too.
            if (profile.Class == IccClass.NamedColor) throw new MagickException("named color profiles cannot transform images");
            bool toConnection = i == 0 && !profile.IsLink || current is not (IccSpace.Xyz or IccSpace.Lab);
            (IccSpace from, IccSpace to) = toConnection || profile.IsLink ? (profile.Space, profile.Connection) : (profile.Connection, profile.Space);
            if (from != current && !(from is IccSpace.Xyz or IccSpace.Lab && current is IccSpace.Xyz or IccSpace.Lab))
                throw new MagickException("color spaces of ICC profiles do not match");
            Matrix3 m = Matrix3.Identity;
            Xyz offset = default;
            if (i > 0 && (profile.IsLink ? profile.Class == IccClass.Abstract : !toConnection))
            {
                // Version 4 perceptual intents always map black to black, and the absolute one never does.
                bool compensate = intent != IccIntent.Absolute
                    && (blackPointCompensation || intent is IccIntent.Perceptual or IccIntent.Saturation && profile.IsVersion4);
                if (intent == IccIntent.Absolute) m = steps[i - 1].Profile is { } white ? Absolute(white, profile) : m;
                else if (compensate) (m, offset) = Compensate(steps[i - 1].Profile is { } previous ? BlackPoint.OfSource(previous, intent) : default, BlackPoint.OfDestination(profile, intent));
            }
            if (profile.IsLink || !toConnection) Connect(stages, current, from, m, offset);
            stages.AddRange(profile.IsLink ? ReadLink(profile, intent) : toConnection ? ReadInput(profile, intent) : ReadOutput(profile, intent));
            current = to;
        }
        Simplify(stages);
        int channels = IccProfile.ChannelsOf(input);
        foreach (IccStage s in stages)
        {
            if (s.Inputs != channels) throw new MagickException("channels of ICC profile do not match");
            channels = s.Outputs;
        }
        if (channels != IccProfile.ChannelsOf(current)) throw new MagickException("channels of ICC profile do not match");
        IccPipeline result = new() { Input = input, Output = current };
        result._stages.AddRange(stages);
        return result;
    }

    /// <summary>ComputeAbsoluteIntent() for complete adaptation, the default.</summary>
    private static Matrix3 Absolute(IccProfile from, IccProfile to)
    {
        Xyz a = from.WhitePoint, b = to.WhitePoint;
        return Matrix3.Diagonal(a.X / b.X, a.Y / b.Y, a.Z / b.Z);
    }

    /// <summary>ComputeBlackPointCompensation()</summary>
    private static (Matrix3, Xyz) Compensate(Xyz from, Xyz to)
    {
        if (from == to) return (Matrix3.Identity, default);
        Xyz w = Xyz.D50;
        double tx = from.X - w.X, ty = from.Y - w.Y, tz = from.Z - w.Z;
        return (Matrix3.Diagonal((to.X - w.X) / tx, (to.Y - w.Y) / ty, (to.Z - w.Z) / tz),
            new(-w.X * (to.X - from.X) / tx / MaxXyz, -w.Y * (to.Y - from.Y) / ty / MaxXyz, -w.Z * (to.Z - from.Z) / tz / MaxXyz));
    }

    /// <summary>AddConversion()</summary>
    private static void Connect(List<IccStage> stages, IccSpace from, IccSpace to, in Matrix3 m, in Xyz offset)
    {
        if (from is not (IccSpace.Xyz or IccSpace.Lab)) return;
        double difference = Math.Abs(offset.X) + Math.Abs(offset.Y) + Math.Abs(offset.Z);
        double[] a = m.ToArray(), identity = Matrix3.Identity.ToArray();
        for (int i = 0; i < 9; i++) difference += Math.Abs(a[i] - identity[i]);
        bool empty = difference < 0.002;
        if (from == IccSpace.Lab && (to == IccSpace.Xyz || !empty)) stages.Add(new LabToXyzStage());
        if (!empty) stages.Add(MatrixStage.Square(m, [offset.X, offset.Y, offset.Z]));
        if (to == IccSpace.Lab && (from == IccSpace.Xyz || !empty)) stages.Add(new XyzToLabStage());
    }

    private static MatrixStage ToV4() => new(StageKind.LabV2ToV4, 3, 3, V2ToV4);
    private static MatrixStage ToV2() => new(StageKind.LabV4ToV2, 3, 3, V4ToV2);

    /// <summary>The table for an intent, else that of the perceptual one, else null.</summary>
    private static List<IccStage>? ReadTable(IccProfile p, string name, IccIntent intent, out bool isLut16)
    {
        isLut16 = false;
        string direction = name == "A2B" ? "D2B" : "B2D";
        if (p.Has(direction + (int)intent))
        {
            (IccSpace from, IccSpace to) = name == "A2B" ? (p.Space, p.Connection) : (p.Connection, p.Space);
            return Normalize(p.ReadElements(direction + (int)intent), from, to);
        }
        // Without the intent asked for, a link falls back on the perceptual elements as they are.
        if (p.IsLink && p.Has(direction + "0")) return p.ReadElements(direction + "0");
        string tag = name + (intent == IccIntent.Absolute ? 1 : (int)intent);
        if (!p.Has(tag)) tag = name + "0";
        return p.Has(tag) ? p.ReadTable(tag, out isLut16) : null;
    }

    /// <summary>Floating-point elements work on Lab and XYZ values as such, not on their encoding.</summary>
    private static List<IccStage> Normalize(List<IccStage> stages, IccSpace from, IccSpace to)
    {
        const double toXyz = 65535.0 / 32768.0, fromXyz = 32768.0 / 65535.0;
        if (from == IccSpace.Lab) stages.Insert(0, new MatrixStage(StageKind.FloatToLab, 3, 3, [100, 0, 0, 0, 255, 0, 0, 0, 255], [0, -128, -128]));
        else if (from == IccSpace.Xyz) stages.Insert(0, new MatrixStage(StageKind.FloatToXyz, 3, 3, Matrix3.Identity.Scale(toXyz).ToArray()));
        if (to == IccSpace.Lab)
            stages.Add(new MatrixStage(StageKind.LabToFloat, 3, 3, [1.0 / 100, 0, 0, 0, 1.0 / 255, 0, 0, 0, 1.0 / 255], [0, 128.0 / 255, 128.0 / 255]));
        else if (to == IccSpace.Xyz) stages.Add(new MatrixStage(StageKind.XyzToFloat, 3, 3, Matrix3.Identity.Scale(fromXyz).ToArray()));
        return stages;
    }

    /// <summary>_cmsReadInputLUT(): from the device to the connection space.</summary>
    private static List<IccStage> ReadInput(IccProfile p, IccIntent intent)
    {
        if (ReadTable(p, "A2B", intent, out bool isLut16) is { } stages)
        {
            if (!isLut16 || p.Connection != IccSpace.Lab) return stages;
            if (p.Space == IccSpace.Lab) stages.Insert(0, ToV2());
            stages.Add(ToV4());
            return stages;
        }
        const double scale = 1.0 / MaxXyz;
        if (p.Space == IccSpace.Gray)
        {
            ToneCurve curve = p.ReadCurve("kTRC");
            if (p.Connection != IccSpace.Lab)
            {
                return [new CurvesStage([curve]), new MatrixStage(StageKind.Matrix, 1, 3, [scale * Xyz.D50.X, scale * Xyz.D50.Y, scale * Xyz.D50.Z])];
            }
            ToneCurve middle = new([0x8080, 0x8080]);
            return [new MatrixStage(StageKind.Matrix, 1, 3, [1, 1, 1]), new CurvesStage([curve, middle, middle])];
        }
        List<IccStage> shaper = [new CurvesStage([p.ReadCurve("rTRC"), p.ReadCurve("gTRC"), p.ReadCurve("bTRC")]), MatrixStage.Square(Colorants(p).Scale(scale))];
        if (p.Connection == IccSpace.Lab) shaper.Add(new XyzToLabStage());
        return shaper;
    }

    /// <summary>_cmsReadOutputLUT(): from the connection space to the device.</summary>
    private static List<IccStage> ReadOutput(IccProfile p, IccIntent intent)
    {
        if (ReadTable(p, "B2A", intent, out bool isLut16) is { } stages)
        {
            if (p.Connection != IccSpace.Lab) return stages;
            UseTrilinear(stages);
            if (!isLut16) return stages;
            stages.Insert(0, ToV2());
            if (p.Space == IccSpace.Lab) stages.Add(ToV4());
            return stages;
        }
        if (p.Space == IccSpace.Gray)
        {
            double[] pick = p.Connection == IccSpace.Lab ? [1, 0, 0] : [0, MaxXyz * Xyz.D50.Y, 0];
            return [new MatrixStage(StageKind.Matrix, 3, 1, pick), new CurvesStage([p.ReadCurve("kTRC").Reverse()])];
        }
        Matrix3 inverse = Colorants(p).Invert() ?? throw new MagickException("color profile cannot be used: singular matrix");
        List<IccStage> shaper = [MatrixStage.Square(inverse.Scale(MaxXyz)),
            new CurvesStage([p.ReadCurve("rTRC").Reverse(), p.ReadCurve("gTRC").Reverse(), p.ReadCurve("bTRC").Reverse()])];
        if (p.Connection == IccSpace.Lab) shaper.Insert(0, new LabToXyzStage());
        return shaper;
    }

    /// <summary>_cmsReadDevicelinkLUT()</summary>
    private static List<IccStage> ReadLink(IccProfile p, IccIntent intent)
    {
        List<IccStage> stages = ReadTable(p, "A2B", intent, out bool isLut16) ?? throw new MagickException("color profile cannot be used: no table");
        if (p.Connection == IccSpace.Lab) UseTrilinear(stages);
        if (!isLut16) return stages;
        if (p.Space == IccSpace.Lab) stages.Insert(0, ToV2());
        if (p.Connection == IccSpace.Lab) stages.Add(ToV4());
        return stages;
    }

    private static void UseTrilinear(List<IccStage> stages)
    {
        for (int i = 0; i < stages.Count; i++) if (stages[i] is ClutStage { Inputs: 3 } c) stages[i] = c.WithTrilinear();
    }

    /// <summary>ReadICCMatrixRGB2XYZ()</summary>
    private static Matrix3 Colorants(IccProfile p)
    {
        if (p.Space != IccSpace.Rgb || p.ReadXyz("rXYZ") is not { } r || p.ReadXyz("gXYZ") is not { } g || p.ReadXyz("bXYZ") is not { } b)
            throw new MagickException("color profile cannot be used: neither tables nor a matrix");
        return new(r.X, g.X, b.X, r.Y, g.Y, b.Y, r.Z, g.Z, b.Z);
    }

    /// <summary>PreOptimize(): drops neighbours that undo each other and multiplies matrices.</summary>
    private static void Simplify(List<IccStage> stages)
    {
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 0; i + 1 < stages.Count; i++)
            {
                IccStage a = stages[i], b = stages[i + 1];
                bool undone = (a.Kind, b.Kind) is (StageKind.XyzToLab, StageKind.LabToXyz) or (StageKind.LabToXyz, StageKind.XyzToLab)
                    or (StageKind.LabV2ToV4, StageKind.LabV4ToV2) or (StageKind.LabV4ToV2, StageKind.LabV2ToV4)
                    or (StageKind.LabToFloat, StageKind.FloatToLab) or (StageKind.XyzToFloat, StageKind.FloatToXyz);
                if (undone) stages.RemoveRange(i, 2);
                else if (a is MatrixStage { Kind: StageKind.Matrix, HasOffset: false, Inputs: 3, Outputs: 3 } m
                    && b is MatrixStage { Kind: StageKind.Matrix, HasOffset: false, Inputs: 3, Outputs: 3 } n)
                {
                    Matrix3 product = Matrix3.FromArray(n.Matrix) * Matrix3.FromArray(m.Matrix);
                    stages.RemoveRange(i, 2);
                    if (!product.IsIdentity(0.00001f)) stages.Insert(i, MatrixStage.Square(product));
                }
                else continue;
                changed = true;
                i--;
                if (i < 0) i = -1;
            }
        }
    }

    public void Prepare(long pixels)
    {
        foreach (IccStage s in _stages) s.Prepare(pixels);
    }

    /// <summary>Scratch memory for a run, in samples: two sets of planes, then integers.</summary>
    public const int FloatScratch = 2 * IccStage.MaxChannels * IccStage.Block, IntScratch = 2 * IccStage.MaxChannels * IccStage.Block;

    /// <summary>
    /// Transforms up to <see cref="IccStage.Block"/> pixels from the first set of planes. Returns the planes with the result,
    /// which are one of the two sets.
    /// </summary>
    public Span<float> Run(Span<float> planes, Span<int> scratch, int count)
    {
        Span<float> a = planes[..(FloatScratch / 2)], b = planes.Slice(FloatScratch / 2, FloatScratch / 2);
        count = (count + 15) & ~15;
        foreach (IccStage s in _stages)
        {
            s.Run(a, b, scratch, count);
            Span<float> swap = a;
            a = b;
            b = swap;
        }
        return a;
    }

    /// <summary>Transforms one colour, given and returned as encoded samples.</summary>
    public (float, float, float) Run(ReadOnlySpan<float> color)
    {
        float[] planes = ArrayPool<float>.Shared.Rent(FloatScratch);
        int[] scratch = ArrayPool<int>.Shared.Rent(IntScratch);
        planes.AsSpan(0, FloatScratch).Clear();
        for (int c = 0; c < color.Length; c++) planes[c * IccStage.Block] = color[c];
        Span<float> r = Run(planes, scratch, 1);
        (float, float, float) result = (r[0], r[IccStage.Block], r[2 * IccStage.Block]);
        ArrayPool<float>.Shared.Return(planes);
        ArrayPool<int>.Shared.Return(scratch);
        return result;
    }
}
