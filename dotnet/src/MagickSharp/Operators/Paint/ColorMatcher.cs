using System.Runtime.CompilerServices;

namespace MagickSharp.Operators;

/// <summary>Tests pixels of one image layout against a colour, with the image's -fuzz.</summary>
internal readonly struct ColorMatcher
{
    private readonly double _red, _green, _blue, _limit, _fuzz;
    private readonly PixelColor _target;
    private readonly Colorspace _space;
    private readonly int _colors;
    private readonly bool _alpha, _general;

    public ColorMatcher(Image image, in PixelColor target)
    {
        (_red, _green, _blue, _target) = (target.Red, target.Green, target.Blue, target);
        _space = image.Colorspace;
        _colors = image.ColorChannels;
        _alpha = image.HasAlpha;
        _fuzz = image.Attributes.Fuzz * image.Attributes.Fuzz;
        _limit = (_fuzz > 0.0 ? 3.0 * _fuzz : Quantum.Epsilon) * (1.0 + Quantum.Epsilon);
        _general = _colors == 4 || target.HasAlpha || FuzzyColor.HasHue(image.Colorspace);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Matches(ReadOnlySpan<float> pixel)
    {
        if (_general) return MatchesAny(pixel);
        double r = pixel[0], g = r, b = r;
        if (_colors == 3) { g = pixel[1]; b = pixel[2]; }
        double distance = 0.0, scale = 1.0;
        if (_alpha)
        {
            double a = pixel[_colors], d = a - Quantum.Range;
            distance = d * d;
            if (ColorMath.IsSignificant(distance, _fuzz)) return false;
            scale = Quantum.Scale * a;
            if (scale <= Quantum.Epsilon) return true;
            distance *= 3.0;
        }
        r -= _red;
        distance += r * r * scale;
        if (!(distance <= _limit)) return false;
        g -= _green;
        distance += g * g * scale;
        if (!(distance <= _limit)) return false;
        b -= _blue;
        return distance + b * b * scale <= _limit;
    }

    private bool MatchesAny(ReadOnlySpan<float> p)
    {
        double a = _alpha ? p[_colors] : Quantum.Range;
        PixelColor c = _colors == 1 ? new(p[0], p[0], p[0], a, 0, _space, _alpha)
            : new(p[0], p[1], p[2], a, _colors == 4 ? p[3] : 0, _space, _alpha);
        return FuzzyColor.Matches(c, _target, _fuzz);
    }
}
