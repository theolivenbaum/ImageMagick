using System.Globalization;

namespace MagickSharp.Operators.Drawing;

/// <summary>Cursor over MVG text: GetNextToken() from token.c plus strtod-style numbers.</summary>
internal sealed class MvgReader(string text, int position = 0)
{
    public string Text = text;
    public int Position = position;

    public bool AtEnd => Position >= Text.Length;
    public char Current => At(Position);

    private char At(int i) => (uint)i < (uint)Text.Length ? Text[i] : '\0';

    internal static bool IsSpace(char c) => c is ' ' or (>= '\t' and <= '\r');

    public void SkipSpace()
    {
        while (IsSpace(Current)) Position++;
    }

    /// <summary>True when a number starts here (IsValidPoint).</summary>
    public bool AtNumber
    {
        get
        {
            Value(Text, Position, out int end);
            return end != Position;
        }
    }

    public string Peek()
    {
        int p = Position;
        string t = Next();
        Position = p;
        return t;
    }

    /// <summary>Next token; empty at the end of the text.</summary>
    public string Next()
    {
        SkipSpace();
        int p = Position;
        char c = At(p);
        string token;
        switch (c)
        {
            case '\0':
                return "";
            case '"' or '\'' or '`' or '{':
            {
                char escape = c switch { '`' => '\'', '{' => '}', _ => c };
                int start = ++p;
                System.Text.StringBuilder? copy = null;
                for (; p < Text.Length; p++)
                {
                    char d = Text[p];
                    if (d == '\\' && (At(p + 1) == escape || At(p + 1) == '\\'))
                    {
                        copy ??= new(Text, start, p - start, Text.Length - start);
                        d = Text[++p];
                    }
                    else if (d == escape) break;
                    copy?.Append(d);
                }
                token = copy?.ToString() ?? Text[start..Math.Min(p, Text.Length)];
                if (p < Text.Length) p++;
                break;
            }
            case '/':
            {
                int start = p++;
                if (At(p) is '>' or '/') p++;
                token = Text[start..p];
                break;
            }
            default:
            {
                int start = p, end = NumberEnd(p);
                if (end != p)
                {
                    p = end;
                    if (At(p) == '%') p++;
                    token = Text[start..p];
                    break;
                }
                if (!char.IsAsciiLetter(c) && c is not ('#' or '<'))
                {
                    p++;
                    token = Text[start..p];
                    break;
                }
                for (; p < Text.Length; p++)
                {
                    char d = Text[p];
                    if ((IsSpace(d) || d is '=' or ',' or ':' or ';') && At(p - 1) != '\\') break;
                    if (p > start && d == '<') break;
                    if (d == '>')
                    {
                        // The C loop breaks here without advancing past '>', but has already copied it.
                        token = Text[start..(p + 1)];
                        goto Finish;
                    }
                    if (d == '(')
                    {
                        for (p++; p < Text.Length; p++)
                            if (Text[p] == ')' && Text[p - 1] != '\\') break;
                        if (p >= Text.Length) break;
                    }
                }
                token = Text[start..Math.Min(p, Text.Length)];
                break;
            }
        }
    Finish:
        Position = Math.Min(p, Text.Length);
        if (token.StartsWith("url(#", StringComparison.OrdinalIgnoreCase))
        {
            int close = token.LastIndexOf(')');
            if (close >= 0) token = token[5..close];
        }
        SkipSpace();
        return token;
    }

    /// <summary>GetNumericSentinel(): end of a number starting at p, or p itself.</summary>
    private int NumberEnd(int start)
    {
        int p = start, digits = 0;
        if (At(p) is '+' or '-') p++;
        for (; char.IsAsciiDigit(At(p)); p++) digits++;
        if (At(p) == '.')
            for (p++; char.IsAsciiDigit(At(p)); p++) digits++;
        switch (At(p))
        {
            case 'E' or 'e' or 'X' or 'x':
                if (digits == 0) return start;
                break;
            case 'I' or 'i' or 'N' or 'n':
                if (digits != 0) return p;
                break;
            default:
                return digits != 0 ? p : start;
        }
        Value(Text, start, out int q);
        if (q != start && char.IsAsciiLetter(At(start)) && (char.IsAsciiLetterOrDigit(At(q)) || At(q) == '_')) return start;
        return q;
    }

    /// <summary>strtod() at <paramref name="start"/>; <paramref name="end"/> equals start when there is no number.</summary>
    internal static double Value(string s, int start, out int end)
    {
        end = start;
        int i = start, n = s.Length;
        if (i + 1 < n && s[i] == '0' && (s[i + 1] | 0x20) == 'x')
        {
            ulong v = 0;
            int d = i + 2;
            bool overflow = false;
            for (; d < n && char.IsAsciiHexDigit(s[d]); d++)
            {
                overflow |= v >> 60 != 0;
                v = v << 4 | (uint)Convert.ToInt32(s[d].ToString(), 16);
            }
            end = d > i + 2 ? d : i + 1;
            return overflow ? ulong.MaxValue : v;
        }
        while (i < n && IsSpace(s[i])) i++;
        int number = i;
        double r = Geometry.ReadDouble(s, ref i);
        if (i != number)
        {
            end = i;
            return r;
        }
        bool negative = false;
        if (i < n && s[i] is '+' or '-') negative = s[i++] == '-';
        ReadOnlySpan<char> rest = s.AsSpan(Math.Min(i, n));
        if (rest.StartsWith("infinity", StringComparison.OrdinalIgnoreCase)) end = i + 8;
        else if (rest.StartsWith("inf", StringComparison.OrdinalIgnoreCase)) end = i + 3;
        else if (rest.StartsWith("nan", StringComparison.OrdinalIgnoreCase))
        {
            end = i + 3;
            return double.NaN;
        }
        else return 0;
        return negative ? double.NegativeInfinity : double.PositiveInfinity;
    }

    internal static MagickException Error(string token) =>
        new($"non-conforming drawing primitive definition `{token}'");

    /// <summary>Value of a whole token that must start with a number.</summary>
    internal static double Value(string token)
    {
        double v = Value(token, 0, out int end);
        return end == 0 ? throw Error(token) : v;
    }

    /// <summary>A number token.</summary>
    public double Number() => Value(Next());

    /// <summary>A number token after an optional comma (the NEXT / IsValidListChar idiom).</summary>
    public double ListNumber()
    {
        string t = Next();
        CheckListCharacter(t);
        if (t.StartsWith(',')) t = Next();
        return Value(t);
    }

    /// <summary>A 0..1 opacity, optionally in percent.</summary>
    public double Opacity()
    {
        string t = Next();
        return Math.Min(Math.Max((t.Contains('%') ? 0.01 : 1.0) * Value(t), 0.0), 1.0);
    }

    internal static void CheckListCharacter(string t)
    {
        char c = t.Length > 0 ? t[0] : '\0';
        if (!char.IsAsciiDigit(c) && c is not ('.' or '+' or '-' or ',' or ' ' or '\t' or '\r' or '\n')) throw Error(t);
    }

    /// <summary>C's %g with <paramref name="digits"/> significant digits.</summary>
    internal static string FormatG(double v, int digits = 6)
    {
        if (v == 0) return double.IsNegative(v) ? "-0" : "0";
        if (!double.IsFinite(v)) return double.IsNaN(v) ? "nan" : v > 0 ? "inf" : "-inf";
        string e = v.ToString("E" + (digits - 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        int split = e.IndexOf('E');
        int exponent = int.Parse(e.AsSpan(split + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (exponent < -4 || exponent >= digits)
        {
            string mantissa = e[..split];
            if (mantissa.Contains('.')) mantissa = mantissa.TrimEnd('0').TrimEnd('.');
            return $"{mantissa}e{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent):00}";
        }
        string f = v.ToString("F" + (digits - 1 - exponent).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return f.Contains('.') ? f.TrimEnd('0').TrimEnd('.') : f;
    }
}
