using System.Globalization;

namespace MagickSharp;

[Flags]
public enum GeometryFlags
{
    None = 0, X = 1, Xi = 1, Y = 2, Psi = 2, Width = 4, Rho = 4, Height = 8, Sigma = 8, Chi = 16,
    XNegative = 32, XiNegative = 32, YNegative = 64, PsiNegative = 64, ChiNegative = 128,
    Percent = 0x1000, Aspect = 0x2000, Less = 0x4000, Greater = 0x8000, Minimum = 0x10000, Area = 0x20000,
    Decimal = 0x40000, Separator = 0x80000, AspectRatio = 0x100000, Maximum = 0x400000,
}

/// <summary>Up to five floating-point values parsed from an ImageMagick geometry string (GeometryInfo).</summary>
public record struct GeometryInfo(double Rho, double Sigma, double Xi, double Psi, double Chi);

/// <summary>Port of MagickCore/geometry.c: geometry string parsing and gravity placement.</summary>
public static class Geometry
{
    /// <summary>ParseGeometry(): floating-point values.</summary>
    public static GeometryFlags Parse(string? text, out GeometryInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(text)) return GeometryFlags.None;
        if (TryParseCoordinates(text, out info))
            return GeometryFlags.Rho | GeometryFlags.Sigma | GeometryFlags.Xi | GeometryFlags.Psi;
        if (!Strip(text, allowSlash: true, out string s, out GeometryFlags flags)) return GeometryFlags.None;
        if (s.Length == 0) return flags;

        int p = 0, q = 0;
        ReadDouble(s, ref q);
        if (q >= s.Length || IsSeparator(s[q]) || s[q] is ':' or ',' or '/')
        {
            int start = p;
            double v = ReadDouble(s, ref p);
            if (p != start) { flags |= GeometryFlags.Rho; info.Rho = v; }
        }
        if (p < s.Length && (IsSeparator(s[p]) || s[p] is ':' or ',' or '/'))
        {
            char separator = s[p++];
            if (!(IsSeparator(separator) || separator == ':') || p >= s.Length || s[p] is not ('+' or '-'))
            {
                int start = p;
                double v = ReadDouble(s, ref p);
                if (p != start) { flags |= GeometryFlags.Sigma; info.Sigma = v; }
            }
        }
        if (ReadOffset(s, ref p, GeometryFlags.Xi, GeometryFlags.XiNegative, ref flags, out double xi)) info.Xi = xi;
        if (ReadOffset(s, ref p, GeometryFlags.Psi, GeometryFlags.PsiNegative, ref flags, out double psi)) info.Psi = psi;
        if (ReadOffset(s, ref p, GeometryFlags.Chi, GeometryFlags.ChiNegative, ref flags, out double chi)) info.Chi = chi;

        if (s.Contains(':'))
        {
            // Normalise sampling factors and ratios (4:2:2 => 2x1).
            if ((flags & GeometryFlags.Sigma) != 0) info.Rho *= Quantum.SafeReciprocal(info.Sigma);
            info.Sigma = 1.0;
            if ((flags & GeometryFlags.Xi) != 0 && info.Xi == 0.0) info.Sigma = 2.0;
        }
        if ((flags & (GeometryFlags.Rho | GeometryFlags.Sigma | GeometryFlags.Xi | GeometryFlags.XiNegative))
            == (GeometryFlags.Rho | GeometryFlags.Xi | GeometryFlags.XiNegative))
        {
            // Negative heights such as 30x-20+10+10.
            info.Sigma = info.Xi;
            flags |= GeometryFlags.Sigma;
            if ((flags & GeometryFlags.Psi) == 0)
            {
                info.Xi = 0;
                flags &= ~GeometryFlags.Xi;
            }
            else
            {
                info.Xi = info.Psi;
                if ((flags & GeometryFlags.Chi) == 0) flags &= ~GeometryFlags.Psi;
                else { info.Psi = info.Chi; flags &= ~GeometryFlags.Chi; }
            }
        }
        if ((flags & GeometryFlags.Percent) != 0)
        {
            if ((flags & (GeometryFlags.Separator | GeometryFlags.Sigma)) == 0) info.Sigma = info.Rho;
            if ((flags & GeometryFlags.Separator) != 0 && (flags & GeometryFlags.Rho) == 0) info.Rho = info.Sigma;
        }
        return flags;
    }

    /// <summary>GetGeometry(): integer size and offset. Fields absent from the string are left untouched.</summary>
    public static GeometryFlags ParseRect(string? text, ref Rect rect)
    {
        if (string.IsNullOrEmpty(text)) return GeometryFlags.None;
        if (!Strip(text, allowSlash: false, out string s, out GeometryFlags flags) || s.Length == 0) return flags;
        int p = 0;
        if (s[p] is not ('+' or '-'))
        {
            int q = 0;
            double v = ReadDouble(s, ref q);
            if (q >= s.Length || IsSeparator(s[q]) || s[q] == ':')
            {
                rect.Width = ToSize(v + 0.5);
                if (q != p) flags |= GeometryFlags.Width;
                p = q;
            }
        }
        if (p < s.Length && (IsSeparator(s[p]) || s[p] == ':'))
        {
            p++;
            if (p >= s.Length || s[p] is not ('+' or '-'))
            {
                int start = p;
                double v = ReadDouble(s, ref p);
                rect.Height = ToSize(v + 0.5);
                if (p != start) flags |= GeometryFlags.Height;
            }
        }
        if (ReadIntOffset(s, ref p, GeometryFlags.X, GeometryFlags.XNegative, ref flags, out int x)) rect.X = x;
        if (ReadIntOffset(s, ref p, GeometryFlags.Y, GeometryFlags.YNegative, ref flags, out int y)) rect.Y = y;
        if ((flags & GeometryFlags.Percent) != 0)
        {
            if ((flags & (GeometryFlags.Separator | GeometryFlags.Height)) == 0)
            {
                rect.Height = rect.Width;
                flags |= GeometryFlags.Height;
            }
            if ((flags & GeometryFlags.Separator) != 0 && (flags & GeometryFlags.Width) == 0) rect.Width = rect.Height;
        }
        return flags;
    }

    /// <summary>
    /// ParseMetaGeometry(): resolves %, !, &lt;, &gt;, ^, @ and ratios against the size already in <paramref name="r"/>.
    /// </summary>
    public static GeometryFlags ParseMeta(string? text, ref Rect r)
    {
        if (string.IsNullOrEmpty(text)) return GeometryFlags.None;
        int sw = r.Width, sh = r.Height;
        GeometryFlags flags = ParseRect(text, ref r);
        GeometryInfo info;
        if ((flags & GeometryFlags.Percent) != 0)
        {
            GeometryFlags pf = Parse(text, out info);
            double sx = (pf & GeometryFlags.Rho) == 0 ? 100.0 : info.Rho;
            double sy = (pf & GeometryFlags.Sigma) == 0 ? sx : info.Sigma;
            r.Width = sw = ToSize(sx * sw / 100.0 + 0.5);
            r.Height = sh = ToSize(sy * sh / 100.0 + 0.5);
        }
        if ((flags & GeometryFlags.AspectRatio) != 0)
        {
            Parse(text, out info);
            double imageRatio = sw * Quantum.SafeReciprocal(sh);
            if (info.Rho >= imageRatio)
            {
                r.Width = sw;
                r.Height = ToSize(Quantum.SafeReciprocal(info.Rho) * sh * imageRatio + 0.5);
            }
            else
            {
                r.Width = ToSize(Quantum.SafeReciprocal(imageRatio) * sw * info.Rho + 0.5);
                r.Height = sh;
            }
            (sw, sh) = (r.Width, r.Height);
        }
        bool hasW = (flags & GeometryFlags.Rho) != 0, hasH = (flags & GeometryFlags.Sigma) != 0;
        if ((flags & GeometryFlags.Aspect) != 0 || (r.Width == sw && r.Height == sh))
        {
            if (!hasW) r.Width = sw;
            if (!hasH) r.Height = sh;
        }
        else
        {
            bool minimum = (flags & GeometryFlags.Minimum) != 0;
            double scale;
            if (sw == 0 || sh == 0) scale = 1.0;
            else if (hasW && hasH)
            {
                double a = (double)r.Width / sw, b = (double)r.Height / sh;
                scale = minimum ? Math.Max(a, b) : Math.Min(a, b);
            }
            else if (hasW)
            {
                scale = (double)r.Width / sw;
                if (minimum) scale = Math.Max(scale, (double)r.Width / sh);
            }
            else
            {
                scale = (double)r.Height / sh;
                if (minimum) scale = Math.Max(scale, (double)r.Height / sw);
            }
            r.Width = ToSize(Math.Max(Math.Floor(scale * sw + 0.5), 1.0));
            r.Height = ToSize(Math.Max(Math.Floor(scale * sh + 0.5), 1.0));
        }
        if ((flags & GeometryFlags.Greater) != 0) { r.Width = Math.Min(r.Width, sw); r.Height = Math.Min(r.Height, sh); }
        if ((flags & GeometryFlags.Less) != 0) { r.Width = Math.Max(r.Width, sw); r.Height = Math.Max(r.Height, sh); }
        if ((flags & GeometryFlags.Area) != 0)
        {
            Parse(text, out info);
            double area = info.Rho + Math.Sqrt(Quantum.Epsilon);
            double k = Quantum.SafeReciprocal(Math.Sqrt((double)sw * sh) * Quantum.SafeReciprocal(Math.Sqrt(area)));
            // The root of a negative area is no number, and changes nothing.
            if (area >= 0.0 && (sw * k < r.Width || sh * k < r.Height))
            {
                r.Width = ToSize(sw * k + 0.5);
                r.Height = ToSize(sh * k + 0.5);
            }
        }
        return flags;
    }

    /// <summary>GravityAdjustGeometry(): places <paramref name="r"/> inside width x height.</summary>
    public static void AdjustForGravity(int width, int height, Gravity gravity, ref Rect r)
    {
        if (r.Height == 0) r.Height = height;
        if (r.Width == 0) r.Width = width;
        r.X = gravity switch
        {
            Gravity.NorthEast or Gravity.East or Gravity.SouthEast => width - r.Width - r.X,
            Gravity.North or Gravity.South or Gravity.Center => (int)(width / 2.0 - r.Width / 2.0 + r.X),
            _ => r.X,
        };
        r.Y = gravity switch
        {
            Gravity.SouthWest or Gravity.South or Gravity.SouthEast => height - r.Height - r.Y,
            Gravity.East or Gravity.West or Gravity.Center => (int)(height / 2.0 - r.Height / 2.0 + r.Y),
            _ => r.Y,
        };
    }

    /// <summary>strtod-like parse at <paramref name="position"/>, which advances only when a number was read.</summary>
    public static double ReadDouble(ReadOnlySpan<char> s, ref int position)
    {
        int i = position, digits = 0;
        if (i < s.Length && s[i] is '+' or '-') i++;
        while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; digits++; }
        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i])) { i++; digits++; }
        }
        if (digits == 0) return 0;
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            int j = i + 1;
            if (j < s.Length && s[j] is '+' or '-') j++;
            if (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
                i = j;
            }
        }
        double v = double.Parse(s[position..i], NumberStyles.Float, CultureInfo.InvariantCulture);
        position = i;
        return v;
    }

    private static bool IsSeparator(char c) => c is 'x' or 'X' or '\u00D7';

    private static int ToSize(double v) => v <= 0 || double.IsNaN(v) ? 0 : v >= int.MaxValue ? int.MaxValue : (int)v;

    private static bool TryParseCoordinates(string text, out GeometryInfo info)
    {
        info = default;
        Span<double> v = stackalloc double[4];
        int p = 0;
        for (int i = 0; i < 4; i++)
        {
            int before = p;
            while (p < text.Length && text[p] == ' ') p++;
            int start = p;
            v[i] = ReadDouble(text, ref p);
            if (p == start) return false;
            if (i == 3) break;
            before = p;
            while (p < text.Length && text[p] is ' ' or ',') p++;
            if (p == before) return false;
        }
        info = new(v[0], v[1], v[2], v[3], 0);
        return true;
    }

    private static bool Strip(string text, bool allowSlash, out string stripped, out GeometryFlags flags)
    {
        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        int n = 0;
        flags = GeometryFlags.None;
        stripped = "";
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            switch (c)
            {
                case '%': flags |= GeometryFlags.Percent; continue;
                case '!': flags |= GeometryFlags.Aspect; continue;
                case '<': flags |= GeometryFlags.Less; continue;
                case '>': flags |= GeometryFlags.Greater; continue;
                case '#': flags |= GeometryFlags.Maximum; continue;
                case '^': flags |= GeometryFlags.Minimum; continue;
                case '@': flags |= GeometryFlags.Area; continue;
                case '(' or ')': continue;
                case 'x' or 'X': flags |= GeometryFlags.Separator; break;
                case '.': flags |= GeometryFlags.Decimal; break;
                case ':': flags |= GeometryFlags.AspectRatio; break;
                case '-' or '+' or ',' or (>= '0' and <= '9') or '\u00D7' or 'e' or 'E': break;
                case '/' when allowSlash: break;
                default: return false;
            }
            buffer[n++] = c;
        }
        stripped = new string(buffer[..n]);
        return true;
    }

    private static bool ReadOffset(string s, ref int p, GeometryFlags value, GeometryFlags negative,
        ref GeometryFlags flags, out double v)
    {
        v = 0;
        if (p >= s.Length || s[p] is not ('+' or '-' or ',' or '/' or ':')) return false;
        if (s[p] is ',' or '/' or ':') p++;
        while (p < s.Length && s[p] is '+' or '-') if (s[p++] == '-') flags ^= negative;
        int start = p;
        v = ReadDouble(s, ref p);
        if (p == start) return false;
        flags |= value;
        if ((flags & negative) != 0) v = -v;
        return true;
    }

    private static bool ReadIntOffset(string s, ref int p, GeometryFlags value, GeometryFlags negative,
        ref GeometryFlags flags, out int v)
    {
        v = 0;
        if (p >= s.Length || s[p] is not ('+' or '-')) return false;
        while (p < s.Length && s[p] is '+' or '-') if (s[p++] == '-') flags ^= negative;
        int start = p;
        v = (int)Math.Ceiling(ReadDouble(s, ref p) - 0.5);
        if (p != start)
        {
            flags |= value;
            if ((flags & negative) != 0) v = -v;
        }
        return true;
    }
}
