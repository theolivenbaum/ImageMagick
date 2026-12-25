namespace MagickSharp;

/// <summary>
/// Weighting functions for resizing and resampling: AcquireResizeFilter() and GetResizeFilterWeight() from
/// MagickCore/resize.c, including the "filter:*" expert settings.
/// </summary>
public sealed class ResizeFilter
{
    private enum Function
    {
        Box, Triangle, CubicBC, Hann, Hamming, Blackman, Gaussian, Quadratic, Jinc, Sinc, SincFast, Kaiser, Welch,
        Bohman, Lagrange, Cosine, CubicSpline, MagicKernelSharp2013, MagicKernelSharp2021,
    }

    /// <summary>
    /// Per filter: the function, its support as a weighting function, its first zero crossing (the scale when it is used
    /// as a window) and B,C values if it is a BC cubic.
    /// </summary>
    private readonly record struct Definition(Function Function, double Support, double Scale, double B = 0, double C = 0);

    private const double JincScale = 1.2196698912665045;
    private const double MagicKernelSupport = 1.5;
    private const double MaxKaiserBeta = 700.0;

    private readonly Function _filter, _window;
    private readonly double _scale, _windowSupport, _sharpSupport;
    private readonly bool _sharpOutput;
    private double _support, _sharpStep = 1.0;
    // Gaussian: sigma, 1/(2 sigma^2). Kaiser: beta, 1/I0(beta). CubicBC: P0 P2 P3 Q0..Q3.
    private readonly double[] _coefficients = new double[7];

    /// <summary>Distance beyond which the filter is taken to be zero, blur included.</summary>
    public double Support => _support * Blur;

    /// <summary>Horizontal stretch of the filter function; above 1 blurs, below 1 sharpens.</summary>
    public double Blur { get; }

    /// <param name="attributes">Supplies the "filter:*" settings.</param>
    /// <param name="cylindrical">Two-dimensional radial use: windowed Sinc filters become windowed Jinc.</param>
    public ResizeFilter(ImageAttributes attributes, FilterType filter, bool cylindrical = false)
    {
        Dictionary<string, string> settings = attributes.Artifacts;
        (FilterType weighting, FilterType window) = Map(filter);
        double blur = 1.0;
        if (cylindrical && weighting == FilterType.SincFast && filter != FilterType.SincFast) weighting = FilterType.Jinc;
        FilterType? requested = NamedFilter(settings, "filter:filter"), requestedWindow = NamedFilter(settings, "filter:window");
        if (settings.ContainsKey("filter:filter"))
        {
            if (requested is { } f) (weighting, window) = (f, FilterType.Box);
            if (requestedWindow is { } w) window = w;
        }
        else if (requestedWindow is { } w) (weighting, window) = (cylindrical ? FilterType.Jinc : FilterType.SincFast, w);

        Definition main = Define(weighting), windowing = Define(window);
        _filter = main.Function;
        _window = windowing.Function;
        _support = main.Support;
        _scale = windowing.Scale;
        if (cylindrical)
            switch (weighting)
            {
                case FilterType.Box: _support = Math.Sqrt(0.5); break;
                case FilterType.Lanczos or FilterType.LanczosSharp or FilterType.Lanczos2 or FilterType.Lanczos2Sharp
                    or FilterType.LanczosRadius:
                    _filter = _window = Function.Jinc;
                    _scale = JincScale;
                    break;
            }
        if (weighting == FilterType.LanczosSharp) blur *= 0.9812505644269356;
        else if (weighting == FilterType.Lanczos2Sharp) blur *= 0.9549963639785485;

        if (Uses(Function.Gaussian))
        {
            double sigma = 0.5;
            if (Number(settings, "filter:sigma") is { } s && double.IsFinite(s)) sigma = s;
            _coefficients[0] = sigma;
            _coefficients[1] = Quantum.SafeReciprocal(2.0 * sigma * sigma);
            if (sigma > 0.5) _support *= 2 * sigma;
        }
        if (Uses(Function.Kaiser))
        {
            double beta = 6.5;
            foreach ((string key, double unit) in new[] { ("filter:alpha", 1.0), ("filter:kaiser-beta", 1.0), ("filter:kaiser-alpha", Math.PI) })
                if (Number(settings, key) * unit is { } b && Math.Abs(b) <= MaxKaiserBeta) beta = b;
            _coefficients[0] = beta;
            _coefficients[1] = Quantum.SafeReciprocal(BesselI0(beta));
        }
        if (Number(settings, "filter:lobes") is { } lobes) _support = Math.Max(Math.Truncate(lobes), 1.0);
        if (_filter == Function.Jinc)
        {
            _support = JincZeros[(int)Math.Clamp(_support, 1.0, 16.0) - 1];
            if (weighting == FilterType.LanczosRadius) blur *= Math.Floor(_support) / _support;
        }
        if (Number(settings, "filter:blur") is { } userBlur) blur *= userBlur;
        Blur = blur >= Quantum.Epsilon ? Math.Min(blur, double.MaxValue) : Quantum.Epsilon;
        if (Number(settings, "filter:support") is { } support && double.IsFinite(support)) _support = Math.Abs(support);
        _windowSupport = _support;
        if (Number(settings, "filter:win-support") is { } ws && double.IsFinite(ws)) _windowSupport = Math.Abs(ws);
        _scale *= Quantum.SafeReciprocal(_windowSupport);
        _sharpSupport = _support;
        _sharpOutput = !cylindrical && _filter is Function.MagicKernelSharp2013 or Function.MagicKernelSharp2021
            && settings.TryGetValue("filter:sharp-grid", out string? grid) && grid.Equals("output", StringComparison.OrdinalIgnoreCase);
        if (Uses(Function.CubicBC))
        {
            (double b, double c) = _window == Function.CubicBC ? (windowing.B, windowing.C) : (main.B, main.C);
            double? userB = Number(settings, "filter:b"), userC = Number(settings, "filter:c");
            // One value alone means a Keys cubic: B + 2C = 1.
            if (userB is not null) (b, c) = (userB.Value, userC ?? (1.0 - userB.Value) / 2.0);
            else if (userC is not null) (b, c) = (1.0 - 2.0 * userC.Value, userC.Value);
            double twoB = b + b;
            // Fused as the compiled original does it: the residue near the end of the support, where the filter should be zero,
            // decides the colour of a pixel whose other neighbours are transparent.
            _coefficients[0] = Math.FusedMultiplyAdd(-1.0 / 3.0, b, 1.0);
            _coefficients[1] = -3.0 + twoB + c;
            _coefficients[2] = Math.FusedMultiplyAdd(-1.5, b, 2.0) - c;
            _coefficients[3] = Math.FusedMultiplyAdd(4.0 / 3.0, b, 4.0 * c);
            _coefficients[4] = Math.FusedMultiplyAdd(-8.0, c, -twoB);
            _coefficients[5] = Math.FusedMultiplyAdd(5.0, c, b);
            _coefficients[6] = Math.FusedMultiplyAdd(-1.0 / 6.0, b, -c);
        }
    }

    private bool Uses(Function f) => _filter == f || _window == f;

    /// <summary>True for a Gaussian without a window, whose weight only depends on the squared distance.</summary>
    internal bool IsPlainGaussian => _filter == Function.Gaussian && _window == Function.Box;

    private static double? Number(Dictionary<string, string> settings, string key)
        => settings.TryGetValue(key, out string? text) ? OptionParser.Number(text) : null;

    private static FilterType? NamedFilter(Dictionary<string, string> settings, string key)
        => settings.TryGetValue(key, out string? text) && OptionParser.TryEnum(text, out FilterType f)
            && f != FilterType.Undefined ? f : null;

    /// <summary>
    /// SetResizeFilterMagnification(): with "filter:sharp-grid=output" the taps of the Sharp step follow the output grid,
    /// so they depend on the enlargement.
    /// </summary>
    internal void SetMagnification(double factor)
    {
        if (!_sharpOutput) return;
        _sharpStep = factor > 1.0 && double.IsFinite(factor) ? 1.0 / factor : 1.0;
        _support = _sharpSupport > MagicKernelSupport
            ? MagicKernelSupport + _sharpStep * (_sharpSupport - MagicKernelSupport) : _sharpSupport;
    }

    /// <summary>GetResizeFilterWeight(): the unnormalised weight at a distance from the sampling point.</summary>
    public double Weight(double distance)
    {
        double x = Math.Abs(distance) * Quantum.SafeReciprocal(Blur);
        double window = _windowSupport < Quantum.Epsilon || _window == Function.Box ? 1.0 : Evaluate(_window, x * _scale);
        return window * Evaluate(_filter, x);
    }

    private static (FilterType Weighting, FilterType Window) Map(FilterType f) => f switch
    {
        FilterType.Hann or FilterType.Hamming or FilterType.Blackman or FilterType.Kaiser or FilterType.Bohman
            => (FilterType.SincFast, f),
        FilterType.Parzen => (FilterType.SincFast, FilterType.Cubic),
        FilterType.Bartlett => (FilterType.SincFast, FilterType.Triangle),
        FilterType.Welch or FilterType.Cosine or FilterType.Lanczos => (FilterType.Lanczos, f),
        FilterType.LanczosSharp or FilterType.Lanczos2 or FilterType.Lanczos2Sharp => (f, f),
        FilterType.LanczosRadius => (f, FilterType.Lanczos),
        _ => (f, FilterType.Box),
    };

    private static Definition Define(FilterType f) => f switch
    {
        FilterType.Point => new(Function.Box, 0.0, 0.5),
        FilterType.Triangle or FilterType.Bartlett => new(Function.Triangle, 1.0, 1.0),
        FilterType.Hermite => new(Function.CubicBC, 1.0, 1.0),
        FilterType.Hann => new(Function.Hann, 1.0, 1.0),
        FilterType.Hamming => new(Function.Hamming, 1.0, 1.0),
        FilterType.Blackman => new(Function.Blackman, 1.0, 1.0),
        FilterType.Gaussian => new(Function.Gaussian, 2.0, 1.5),
        FilterType.Quadratic => new(Function.Quadratic, 1.5, 1.5),
        FilterType.Cubic or FilterType.Parzen or FilterType.Spline => new(Function.CubicBC, 2.0, 2.0, 1.0),
        FilterType.Catrom => new(Function.CubicBC, 2.0, 1.0, 0.0, 0.5),
        FilterType.Mitchell => new(Function.CubicBC, 2.0, 8.0 / 7.0, 1.0 / 3.0, 1.0 / 3.0),
        FilterType.Jinc => new(Function.Jinc, 3.0, JincScale),
        FilterType.Sinc => new(Function.Sinc, 4.0, 1.0),
        FilterType.SincFast => new(Function.SincFast, 4.0, 1.0),
        FilterType.Kaiser => new(Function.Kaiser, 1.0, 1.0),
        FilterType.Welch => new(Function.Welch, 1.0, 1.0),
        FilterType.Bohman => new(Function.Bohman, 1.0, 1.0),
        FilterType.Lagrange => new(Function.Lagrange, 2.0, 1.0),
        FilterType.Lanczos or FilterType.LanczosSharp or FilterType.LanczosRadius => new(Function.SincFast, 3.0, 1.0),
        FilterType.Lanczos2 or FilterType.Lanczos2Sharp => new(Function.SincFast, 2.0, 1.0),
        FilterType.Robidoux => new(Function.CubicBC, 2.0, 1.1685777620836932, 0.37821575509399867, 0.31089212245300067),
        FilterType.RobidouxSharp => new(Function.CubicBC, 2.0, 1.105822933719019, 0.2620145123990142, 0.3689927438004929),
        FilterType.Cosine => new(Function.Cosine, 1.0, 1.0),
        FilterType.CubicSpline => new(Function.CubicSpline, 2.0, 0.5),
        FilterType.MagicKernelSharp2013 => new(Function.MagicKernelSharp2013, 2.5, 1.0),
        FilterType.MagicKernelSharp2021 => new(Function.MagicKernelSharp2021, 4.5, 1.0),
        _ => new(Function.Box, 0.5, 0.5),
    };

    /// <summary>Zero crossings of Jinc(x pi): the support for a number of lobes.</summary>
    private static ReadOnlySpan<double> JincZeros =>
    [
        1.2196698912665045, 2.2331305943815286, 3.2383154841662362, 4.2410628637960699, 5.2427643768701817,
        6.2439216898644877, 7.2447598687199570, 8.2453949139520427, 9.2458926849494673, 10.246293348754916,
        11.246622794877883, 12.246898461138105, 13.247132522181061, 14.247333735806849, 15.247508563037300,
        16.247661874700962,
    ];

    private double Evaluate(Function f, double x)
    {
        double[] k = _coefficients;
        switch (f)
        {
            case Function.Triangle: return x < 1.0 ? 1.0 - x : 0.0;
            case Function.CubicBC:
                if (x < 1.0) return Math.FusedMultiplyAdd(x, x * Math.FusedMultiplyAdd(x, k[2], k[1]), k[0]);
                return x < 2.0 ? Math.FusedMultiplyAdd(x, Math.FusedMultiplyAdd(x, Math.FusedMultiplyAdd(x, k[6], k[5]), k[4]), k[3]) : 0.0;
            case Function.Hann: return 0.5 + 0.5 * Math.Cos(Math.PI * x);
            case Function.Hamming: return 0.54 + 0.46 * Math.Cos(Math.PI * x);
            case Function.Blackman:
            {
                double c = Math.Cos(Math.PI * x);
                return 0.34 + c * (0.5 + c * 0.16);
            }
            case Function.Bohman:
            {
                double c = Math.Cos(Math.PI * x);
                return (1.0 - x) * c + 1.0 / Math.PI * Math.Sqrt(1.0 - c * c);
            }
            case Function.Cosine: return Math.Cos(Math.PI / 2.0 * x);
            case Function.Gaussian: return Math.Exp(-k[1] * x * x);
            case Function.Quadratic: return MagicKernel(x);
            case Function.Jinc: return x == 0.0 ? 0.5 * Math.PI : BesselOrderOne(Math.PI * x) / x;
            case Function.Sinc: return x == 0.0 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            case Function.SincFast: return SincFast(x);
            case Function.Kaiser: return k[1] * BesselI0(k[0] * Math.Sqrt(1.0 - x * x));
            case Function.Welch: return x < 1.0 ? 1.0 - x * x : 0.0;
            case Function.Lagrange: return Lagrange(x);
            case Function.CubicSpline: return CubicSpline(x);
            case Function.MagicKernelSharp2013: return MagicKernelSharp2013(x);
            case Function.MagicKernelSharp2021: return MagicKernelSharp2021(x);
            default: return 1.0;
        }
    }

    private static double SincFast(double x)
    {
        if (x > 4.0) return Math.Sin(Math.PI * x) / (Math.PI * x);
        double xx = x * x;
        double p = 0.173611107357320220183368594093166520811e-2 + xx * (-0.384240921114946632192116762889211361285e-3
            + xx * (0.394201182359318128221229891724947048771e-4 + xx * (-0.250963301609117217660068889165550534856e-5
            + xx * (0.111902032818095784414237782071368805120e-6 + xx * (-0.372895101408779549368465614321137048875e-8
            + xx * (0.957694196677572570319816780188718518330e-10 + xx * (-0.187208577776590710853865174371617338991e-11
            + xx * (0.253524321426864752676094495396308636823e-13 + xx * -0.177084805010701112639035485248501049364e-15))))))));
        return (xx - 1.0) * (xx - 4.0) * (xx - 9.0) * (xx - 16.0) * p;
    }

    private double Lagrange(double x)
    {
        if (x > _support) return 0.0;
        int order = (int)Math.Min(2.0 * _windowSupport, 1024.0);
        int n = (int)Math.Min(_windowSupport + x, order);
        double value = 1.0;
        for (int i = 0; i < order; i++) if (i != n) value *= (n - i - x) / (n - i);
        return value;
    }

    private double CubicSpline(double x)
    {
        if (_support <= 2.0)
        {
            if (x < 1.0) return ((x - 9.0 / 5.0) * x - 1.0 / 5.0) * x + 1.0;
            return x < 2.0 ? ((-1.0 / 3.0 * (x - 1.0) + 4.0 / 5.0) * (x - 1.0) - 7.0 / 15.0) * (x - 1.0) : 0.0;
        }
        if (_support <= 3.0)
        {
            if (x < 1.0) return ((13.0 / 11.0 * x - 453.0 / 209.0) * x - 3.0 / 209.0) * x + 1.0;
            if (x < 2.0) return ((-6.0 / 11.0 * (x - 1.0) + 270.0 / 209.0) * (x - 1.0) - 156.0 / 209.0) * (x - 1.0);
            return x < 3.0 ? ((1.0 / 11.0 * (x - 2.0) - 45.0 / 209.0) * (x - 2.0) + 26.0 / 209.0) * (x - 2.0) : 0.0;
        }
        if (x < 1.0) return ((49.0 / 41.0 * x - 6387.0 / 2911.0) * x - 3.0 / 2911.0) * x + 1.0;
        if (x < 2.0) return ((-24.0 / 41.0 * (x - 1.0) + 4032.0 / 2911.0) * (x - 1.0) - 2328.0 / 2911.0) * (x - 1.0);
        if (x < 3.0) return ((6.0 / 41.0 * (x - 2.0) - 1008.0 / 2911.0) * (x - 2.0) + 582.0 / 2911.0) * (x - 2.0);
        return x < 4.0 ? ((-1.0 / 41.0 * (x - 3.0) + 168.0 / 2911.0) * (x - 3.0) - 97.0 / 2911.0) * (x - 3.0) : 0.0;
    }

    /// <summary>The quadratic B-spline.</summary>
    private static double MagicKernel(double x)
    {
        double a = Math.Abs(x);
        return a < 0.5 ? 0.75 - a * a : a < 1.5 ? 0.5 * (a - 1.5) * (a - 1.5) : 0.0;
    }

    private double MagicKernelSharp2013(double x)
    {
        if (_sharpStep != 1.0)
            return 1.5 * MagicKernel(x) - 0.25 * (MagicKernel(x - _sharpStep) + MagicKernel(x + _sharpStep));
        if (x < 0.5) return 0.625 + 1.75 * (0.5 - x) * (0.5 + x);
        if (x < 1.5) return (1.0 - x) * (1.75 - x);
        return x < 2.5 ? -0.125 * (2.5 - x) * (2.5 - x) : 0.0;
    }

    private double MagicKernelSharp2021(double x)
    {
        double s = _sharpStep;
        if (s != 1.0)
            return (204.0 * MagicKernel(x) - 35.0 * (MagicKernel(x - s) + MagicKernel(x + s))
                + 6.0 * (MagicKernel(x - 2.0 * s) + MagicKernel(x + 2.0 * s))
                - (MagicKernel(x - 3.0 * s) + MagicKernel(x + 3.0 * s))) / 144.0;
        if (x < 0.5) return 577.0 / 576.0 - 239.0 / 144.0 * x * x;
        if (x < 1.5) return 35.0 / 36.0 * (x - 1.0) * (x - 239.0 / 140.0);
        if (x < 2.5) return 1.0 / 6.0 * (x - 2.0) * (65.0 / 24.0 - x);
        if (x < 3.5) return 1.0 / 36.0 * (x - 3.0) * (x - 3.75);
        return x < 4.5 ? -1.0 / 288.0 * (x - 4.5) * (x - 4.5) : 0.0;
    }

    private static double BesselI0(double x)
    {
        if (double.IsNaN(x)) return 1.0;
        x = Math.Min(Math.Abs(x), MaxKaiserBeta);
        double sum = 1.0, y = x * x / 4.0, t = y;
        for (int i = 2; t > Quantum.Epsilon && i < 4096; i++)
        {
            sum += t;
            t *= y / ((double)i * i);
        }
        return sum;
    }

    private static double BesselOrderOne(double x)
    {
        if (x == 0.0) return 0.0;
        double p = x;
        x = Math.Abs(x);
        if (x < 8.0) return p * Ratio(J1P, J1Q, x * x);
        double y = 8.0 / x * (8.0 / x);
        double q = Math.Sqrt(2.0 / (Math.PI * x)) * (Ratio(P1P, P1Q, y) * (1.0 / Math.Sqrt(2.0) * (Math.Sin(x) - Math.Cos(x)))
            - 8.0 / x * Ratio(Q1P, Q1Q, y) * (-1.0 / Math.Sqrt(2.0) * (Math.Sin(x) + Math.Cos(x))));
        return p < 0.0 ? -q : q;
    }

    private static double Ratio(ReadOnlySpan<double> numerator, ReadOnlySpan<double> denominator, double y)
    {
        double p = numerator[^1], q = denominator[^1];
        for (int i = numerator.Length - 2; i >= 0; i--)
        {
            p = p * y + numerator[i];
            q = q * y + denominator[i];
        }
        return p / q;
    }

    private static ReadOnlySpan<double> J1P =>
    [
        0.581199354001606143928050809e+21, -0.6672106568924916298020941484e+20, 0.2316433580634002297931815435e+19,
        -0.3588817569910106050743641413e+17, 0.2908795263834775409737601689e+15, -0.1322983480332126453125473247e+13,
        0.3413234182301700539091292655e+10, -0.4695753530642995859767162166e+7, 0.270112271089232341485679099e+4,
    ];

    private static ReadOnlySpan<double> J1Q =>
    [
        0.11623987080032122878585294e+22, 0.1185770712190320999837113348e+20, 0.6092061398917521746105196863e+17,
        0.2081661221307607351240184229e+15, 0.5243710262167649715406728642e+12, 0.1013863514358673989967045588e+10,
        0.1501793594998585505921097578e+7, 0.1606931573481487801970916749e+4, 0.1e+1,
    ];

    private static ReadOnlySpan<double> P1P =>
    [
        0.352246649133679798341724373e+5, 0.62758845247161281269005675e+5, 0.313539631109159574238669888e+5,
        0.49854832060594338434500455e+4, 0.2111529182853962382105718e+3, 0.12571716929145341558495e+1,
    ];

    private static ReadOnlySpan<double> P1Q =>
    [
        0.352246649133679798068390431e+5, 0.626943469593560511888833731e+5, 0.312404063819041039923015703e+5,
        0.4930396490181088979386097e+4, 0.2030775189134759322293574e+3, 0.1e+1,
    ];

    private static ReadOnlySpan<double> Q1P =>
    [
        0.3511751914303552822533318e+3, 0.7210391804904475039280863e+3, 0.4259873011654442389886993e+3,
        0.831898957673850827325226e+2, 0.45681716295512267064405e+1, 0.3532840052740123642735e-1,
    ];

    private static ReadOnlySpan<double> Q1Q =>
    [
        0.74917374171809127714519505e+4, 0.154141773392650970499848051e+5, 0.91522317015169922705904727e+4,
        0.18111867005523513506724158e+4, 0.1038187585462133728776636e+3, 0.1e+1,
    ];
}
