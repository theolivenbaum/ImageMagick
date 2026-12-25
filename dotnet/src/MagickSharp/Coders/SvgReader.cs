using System.Text;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>
/// Turns SVG into MVG, like the internal renderer of coders/svg.c (MSVG) with all its limits. The text it writes is the same.
/// </summary>
internal sealed class SvgReader(MagickSettings settings) : IXmlSink
{
    private const double Density = 96.0;
    private const int MaxGlyphs = 65536;

    private readonly StringBuilder _out = new(), _text = new();
    private readonly List<double> _scale = [1.0];
    private string? _encoding, _stopColor, _offset, _vertices, _url;
    private double _pointSize, _cx, _cy, _major, _minor, _angle, _x1, _y1, _x2, _y2, _x, _y, _boxWidth, _boxHeight, _textX, _textY, _radiusX, _radiusY;
    private double _viewX, _viewY, _viewWidth, _viewHeight;
    private int _glyphs;

    public string? Title { get; private set; }
    public string? Comments { get; private set; }

    /// <summary>MVG text for the document.</summary>
    /// <param name="width">From -size, or 0.</param>
    public string Convert(ReadOnlySpan<byte> data, int width, int height)
    {
        (_boxWidth, _boxHeight) = (width, height);
        XmlScanner.Parse(data, this);
        return _out.ToString();
    }

    private static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static string G(double v) => MvgReader.FormatG(v);
    private static double Number(string token) => MvgReader.Value(token, 0, out _);

    private void Line(FormattableString s)
    {
        object?[] a = s.GetArguments();
        for (int i = 0; i < a.Length; i++) if (a[i] is double d) a[i] = G(d);
        _out.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, s.Format, a).Append('\n');
    }

    /// <summary>EscapeString() for a value between double quotes, on one line.</summary>
    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>GetUserSpaceCoordinateValue(): percentages refer to the view box, by width (1), height (-1) or neither (0).</summary>
    private double Length(int type, string text)
    {
        MvgReader r = new(text);
        string token = r.Next();
        double v = Number(token);
        if (token.Contains('%'))
        {
            if (type > 0) return _viewWidth < Quantum.Epsilon ? 0.0 : _viewWidth * v / 100.0;
            if (type < 0) return _viewHeight < Quantum.Epsilon ? 0.0 : _viewHeight * v / 100.0;
            return double.Hypot(v - _viewWidth, v - _viewHeight) / Math.Sqrt(2.0) / 100.0;
        }
        string unit = r.Next();
        return (unit.Length < 2 ? "" : unit[..2].ToLowerInvariant()) switch
        {
            "cm" => Density * _scale[0] / 2.54 * v, "em" => _pointSize * v, "ex" => _pointSize * v / 2.0, "in" => Density * _scale[0] * v,
            "mm" => Density * _scale[0] / 25.4 * v, "pc" => Density * _scale[0] / 6.0 * v, "pt" => _scale[0] * v, _ => v,
        };
    }

    /// <summary>SVGStripString(): without CSS comments, on one line, and trimmed of blanks and quotes if asked for.</summary>
    private static string Strip(string s, bool trim)
    {
        if (s.Contains("/*", StringComparison.Ordinal))
        {
            StringBuilder b = new(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*')
                {
                    int end = s.IndexOf("*/", i, StringComparison.Ordinal);
                    if (end < 0) break;
                    i = end + 2;
                    if (i >= s.Length) break;
                }
                b.Append(s[i]);
            }
            s = b.ToString();
        }
        if (trim && s.Length > 0)
        {
            int p = 0, q = s.Length - 1;
            while (p < s.Length && MvgReader.IsSpace(s[p])) p++;
            if (p < s.Length && s[p] is '\'' or '"' && p < s.Length) p++;
            while (q > p && MvgReader.IsSpace(s[q])) q--;
            if (q > p && s[q] is '\'' or '"' && q > p) q--;
            s = p > q ? "" : s[p..(q + 1)];
        }
        return s.Replace('\n', ' ').Replace('\r', ' ');
    }

    /// <summary>Pieces between either of two separators.</summary>
    private static string[] Pairs(string text, char key, char value) => Array.ConvertAll(text.Split(key, value), static t => Strip(t, trim: true));

    /// <summary>SVGSanitizeNumberList(): the leading numbers of a list, separated by blanks.</summary>
    private static string Numbers(string? s, bool percent)
    {
        if (s is null) return "";
        StringBuilder b = new();
        char At(int i) => i < s.Length ? s[i] : '\0';
        static bool Separator(char c) => c is '\0' or ',' || MvgReader.IsSpace(c);
        for (int p = 0; ;)
        {
            while (p < s.Length && Separator(s[p])) p++;
            if (p >= s.Length) break;
            int start = p, digits = 0;
            if (s[p] is '+' or '-') p++;
            for (; char.IsAsciiDigit(At(p)); p++) digits++;
            if (At(p) == '.') for (p++; char.IsAsciiDigit(At(p)); p++) digits++;
            if (digits == 0) break;
            if (At(p) is 'e' or 'E')
            {
                int e = p + 1;
                if (At(e) is '+' or '-') e++;
                if (!char.IsAsciiDigit(At(e))) break;
                while (char.IsAsciiDigit(At(e))) e++;
                p = e;
            }
            if (percent && At(p) == '%') p++;
            if (!Separator(At(p)) && At(p) is not ('-' or '+' or '.')) break;
            if (b.Length > 0) b.Append(' ');
            b.Append(s, start, p - start);
        }
        return b.ToString();
    }

    private static string LocalName(string name) => name[(name.IndexOf(':') + 1)..];

    public void Declared(string? encoding) => _encoding = encoding;

    public void Comment(string text) => Comments = Comments is null ? text : Comments + "\n" + text;

    public void Text(string text) => _text.Append(Strip(text, trim: false));

    private void Push(string id) => _out.Append(id.Length == 0 ? "push graphic-context\n" : $"push graphic-context \"{id}\"\n");

    private void Pop() => _out.Append("pop graphic-context\n");

    private void WriteText(double x, double y)
    {
        string text = _text.ToString();
        foreach (Rune _ in text.EnumerateRunes()) _glyphs++;
        double limit = settings.Option("svg:max-text-glyphs") is not { } most ? MaxGlyphs : most.Equals("unlimited", StringComparison.OrdinalIgnoreCase) ? double.PositiveInfinity : OptionParser.Number(most);
        if (_glyphs > limit) throw new MagickException($"too much text in the document (more with -define svg:max-text-glyphs) `{limit}'");
        Line($"text {x},{y} \"{text.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"");
        _text.Clear();
    }

    public void Start(string name, List<(string Name, string Value)> attributes)
    {
        _scale.Add(_scale[^1]);
        string id = "", color = "none";
        string? style = null;
        if (Is(name, "image") || Is(name, "pattern") || Is(name, "rect") || Is(name, "text") || Is(name, "use")) (_x, _y) = (0.0, 0.0);
        foreach ((string key, string raw) in attributes)
        {
            string value = Escape(raw);
            if (!Coordinate(key, value))
            {
                if (Is(key, "fx")) _major = Length(1, value);
                else if (Is(key, "fy")) _minor = Length(-1, value);
                else if (Is(key, "id")) id = value;
                else if (Is(key, "r")) _angle = Length(0, value);
            }
        }
        name = LocalName(name);
        Open(name, id);
        foreach ((string key, string raw) in attributes) Attribute(name, key, Escape(raw), ref color, ref style);
        if (style is not null) Style(style);
        if (Is(name, "svg")) Canvas(attributes.Count > 0);
    }

    /// <summary>Attributes that only store a position or a size.</summary>
    private bool Coordinate(string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "cx": _cx = Length(1, value); return true;
            case "cy": _cy = Length(-1, value); return true;
            case "height": _boxHeight = Length(-1, value); return true;
            case "width": _boxWidth = Length(1, value); return true;
            case "x": _x = Length(1, value); return true;
            case "x1": _x1 = Length(1, value); return true;
            case "x2": _x2 = Length(1, value); return true;
            case "y": _y = Length(-1, value); return true;
            case "y1": _y1 = Length(-1, value); return true;
            case "y2": _y2 = Length(-1, value); return true;
            default: return false;
        }
    }

    private void Open(string name, string id)
    {
        switch (name.ToLowerInvariant())
        {
            case "circle" or "ellipse" or "foreignobject" or "g" or "image" or "line" or "path" or "polygon" or "polyline" or "rect" or "use": Push(id); break;
            case "clippath": Line($"push clip-path \"{id}\""); break;
            case "defs": Line($"push defs"); break;
            case "lineargradient": Line($"push gradient \"{id}\" linear {_x1},{_y1} {_x2},{_y2}"); break;
            case "mask": Line($"push mask \"{id}\""); break;
            case "pattern": Line($"push pattern \"{id}\" {_x},{_y} {_boxWidth},{_boxHeight}"); break;
            case "radialgradient": Line($"push gradient \"{id}\" radial {_cx},{_cy} {_major},{_minor} {_angle}"); break;
            case "svg":
                Push(id);
                _out.Append("compliance \"SVG\"\nfill \"black\"\nfill-opacity 1\nstroke \"none\"\nstroke-width 1\nstroke-opacity 1\nfill-rule nonzero\n");
                break;
            case "symbol": _out.Append(id.Length == 0 ? "push symbol\n" : $"push symbol \"{id}\"\n"); break;
            case "text":
                Push(id);
                (_textX, _textY) = (_x, _y);
                (_x, _y, _boxWidth, _boxHeight) = (0.0, 0.0, 0.0, 0.0);
                break;
            case "tspan":
                if (_text.Length > 0) WriteText(_textX, _textY);
                Push(id);
                break;
        }
    }

    private void Attribute(string name, string key, string value, ref string color, ref string? style)
    {
        if (Coordinate(key, value)) return;
        switch (key.ToLowerInvariant())
        {
            case "angle": Line($"angle {Length(0, value)}"); break;
            case "class":
            {
                MvgReader r = new(value);
                string token = r.Next();
                if (token == ",") token = r.Next();
                Line($"class \"{(token.Length > 0 ? value : "none")}\"");
                break;
            }
            case "color": color = value; break;
            case "d" or "points" or "verts": _vertices = value; break;
            case "dx":
            {
                double dx = Length(1, value);
                _x += dx;
                _textX += dx;
                if (Is(name, "text")) Line($"translate {dx},0.0");
                break;
            }
            case "dy":
            {
                double dy = Length(-1, value);
                _y += dy;
                _textY += dy;
                if (Is(name, "text")) Line($"translate 0.0,{dy}");
                break;
            }
            case "font-size":
                _pointSize = value.ToLowerInvariant() switch
                {
                    "xx-small" => 6.144, "x-small" => 7.68, "small" => 9.6, "medium" => 12.0, "large" => 14.4, "x-large" => 17.28, "xx-large" => 20.736,
                    _ => Length(0, value),
                };
                Line($"font-size {_pointSize}");
                break;
            case "gradienttransform": Transform(value, gradient: true); break;
            case "transform": Transform(value, gradient: false); break;
            case "gradientunits": Line($"gradient-units \"{value}\""); break;
            case "href" or "xlink:href" or "path": _url = value; break;
            case "major": _major = Length(1, value); break;
            case "minor": _minor = Length(-1, value); break;
            case "offset": _offset = value; break;
            case "r": (_major, _minor) = (Length(1, value), Length(-1, value)); break;
            case "rotate":
            {
                double angle = Length(0, value);
                Line($"translate {_x},{_y}");
                (_x, _y) = (0.0, 0.0);
                Line($"rotate {angle}");
                break;
            }
            case "rx":
                if (Is(name, "ellipse")) _major = Length(1, value);
                else _radiusX = Length(1, value);
                break;
            case "ry":
                if (Is(name, "ellipse")) _minor = Length(-1, value);
                else _radiusY = Length(-1, value);
                break;
            case "style": style = value; break;
            case "viewbox":
            {
                MvgReader r = new(value);
                _viewX = Number(r.Next());
                _viewY = Number(Item(r));
                _viewWidth = Number(Item(r));
                if (_boxWidth < Quantum.Epsilon) _boxWidth = _viewWidth;
                _viewHeight = Number(Item(r));
                if (_boxHeight == 0) _boxHeight = _viewHeight;
                break;
            }
            default: Presentation(key, value, color); break;
        }
    }

    private static string Item(MvgReader r)
    {
        string token = r.Next();
        return token.StartsWith(',') ? r.Next() : token;
    }

    /// <summary>Properties that attributes and styles write alike.</summary>
    private void Presentation(string key, string value, string color)
    {
        switch (key.ToLowerInvariant())
        {
            case "clip-path" or "clip-rule" or "fill-rule" or "fill-opacity" or "font-family" or "font-stretch" or "font-style" or "font-weight" or "kerning"
                or "letter-spacing" or "mask" or "opacity" or "stroke-dasharray" or "stroke-linecap" or "stroke-linejoin" or "stroke-miterlimit" or "stroke-opacity"
                or "text-align" or "text-anchor":
                Line($"{key.ToLowerInvariant()} \"{value}\"");
                break;
            case "clippathunits": Line($"clip-units \"{value}\""); break;
            case "fill" or "stroke": Line($"{key.ToLowerInvariant()} \"{(Is(value, "currentColor") ? color : value)}\""); break;
            case "fillcolor": Line($"fill \"{value}\""); break;
            case "shape-rendering": Line($"stroke-antialias {(Is(value, "crispEdges") ? 0 : 1)}"); break;
            case "stop-color": _stopColor = value; break;
            case "stroke-dashoffset" or "stroke-width": Line($"{key.ToLowerInvariant()} {Length(1, value)}"); break;
            case "text-decoration":
                if (value.ToLowerInvariant() is "underline" or "line-through" or "overline") Line($"decorate {value.ToLowerInvariant()}");
                break;
            case "text-antialiasing": Line($"text-antialias {(Is(value, "true") ? 1 : 0)}"); break;
        }
    }

    /// <summary>SVGProcessStyleElement(): CSS declarations.</summary>
    private void Style(string style)
    {
        string[] tokens = Pairs(style, ':', ';');
        for (int i = 0; i < tokens.Length - 1; i += 2)
        {
            if (!Is(tokens[i], "font-size")) continue;
            _pointSize = Length(0, tokens[i + 1]);
            Line($"font-size {_pointSize}");
        }
        string color = "none";
        for (int i = 0; i < tokens.Length - 1; i += 2)
        {
            string key = tokens[i], value = Escape(tokens[i + 1]);
            switch (key.ToLowerInvariant())
            {
                case "color":
                    color = value;
                    Line($"currentColor \"{color}\"");
                    break;
                case "fill" or "stroke" when Is(value, "#000000ff"): Line($"{key.ToLowerInvariant()} '#000000'"); break;
                case "font":
                {
                    string[] words = value.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
                    if (words.Length < 3) break;
                    int first = 0;
                    if (Length(0, words[0]) == 0) Line($"font-style \"{words[first++]}\"");
                    Line($"font-size \"{words[first]}\"");
                    Line($"font-family \"{words[first + 1]}\"");
                    break;
                }
                case "font-size":
                    _pointSize = Length(0, value);
                    Line($"font-size {_pointSize}");
                    break;
                case "offset": Line($"offset {Length(1, value)}"); break;
                default: Presentation(key, value, color); break;
            }
        }
    }

    private void Transform(string value, bool gradient)
    {
        Affine t = Affine.Identity;
        string[] tokens = Pairs(value, '(', ')');
        for (int i = 0; i < tokens.Length - 1; i += 2)
        {
            string v = tokens[i + 1];
            Affine a = Affine.Identity;
            switch (tokens[i].ToLowerInvariant())
            {
                case "matrix":
                {
                    MvgReader r = new(v);
                    r.Next();
                    a = new(Number(v), Number(Item(r)), Number(Item(r)), Number(Item(r)), Number(Item(r)), Number(Item(r)));
                    break;
                }
                case "rotate":
                {
                    double angle = gradient ? Length(0, v) : Number(v), radians = Math.PI * (angle % 360.0) / 180.0;
                    a = new(Math.Cos(radians), Math.Sin(radians), -Math.Sin(radians), Math.Cos(radians), 0, 0);
                    if (gradient) break;
                    MvgReader r = new(v);
                    r.Next();
                    double x = Number(Item(r)), y = Number(Item(r));
                    a.Tx = -1.0 * (_x + x * Math.Cos(radians) - y * Math.Sin(radians)) + x;
                    a.Ty = -1.0 * (_y + x * Math.Sin(radians) + y * Math.Cos(radians)) + y;
                    break;
                }
                case "scale":
                    a.Sx = a.Sy = Length(1, v);
                    if (Second(v) is { } second) a.Sy = Length(-1, second);
                    _scale[^1] = a.Expansion;
                    break;
                case "skewx": a.Ry = Math.Tan(Math.PI * (Length(1, v) % 360.0) / 180.0); break;
                case "skewy": a.Rx = Math.Tan(Math.PI * (Length(-1, v) % 360.0) / 180.0); break;
                case "translate":
                    a.Tx = Length(1, v);
                    a.Ty = Second(v) is { } down ? Length(-1, down) : gradient ? a.Tx : 0.0;
                    break;
            }
            t = new(a.Sx * t.Sx + a.Ry * t.Rx, a.Rx * t.Sx + a.Sy * t.Rx, a.Sx * t.Ry + a.Ry * t.Sy, a.Rx * t.Ry + a.Sy * t.Sy,
                a.Tx * t.Sx + a.Ty * t.Ry + t.Tx, a.Tx * t.Rx + a.Ty * t.Sy + t.Ty);
        }
        Line($"affine {t.Sx} {t.Rx} {t.Ry} {t.Sy} {t.Tx} {t.Ty}");

        static string? Second(string v)
        {
            for (int i = 0; i < v.Length; i++) if (v[i] == ',' || MvgReader.IsSpace(v[i])) return v[(i + 1)..];
            return null;
        }
    }

    private void Canvas(bool hasAttributes)
    {
        if (_encoding is not null) Line($"encoding \"{_encoding}\"");
        if (!hasAttributes) return;
        if (_viewWidth < Quantum.Epsilon || _viewHeight < Quantum.Epsilon) (_viewX, _viewY, _viewWidth, _viewHeight) = (_x, _y, _boxWidth, _boxHeight);
        double width = _boxWidth >= Quantum.Epsilon ? Math.Floor(Math.Min(_boxWidth + 0.5, long.MaxValue)) : 0;
        double height = _boxHeight >= Quantum.Epsilon ? Math.Floor(Math.Min(_boxHeight + 0.5, long.MaxValue)) : 0;
        Line($"viewbox 0 0 {MvgReader.FormatG(width, 17)} {MvgReader.FormatG(height, 17)}");
        double sx = Quantum.SafeReciprocal(_viewWidth) * width, sy = Quantum.SafeReciprocal(_viewHeight) * height;
        Line($"affine {sx} 0 0 {sy} {(_viewX != 0.0 ? -sx * _viewX : 0.0)} {(_viewY != 0.0 ? -sy * _viewY : 0.0)}");
    }

    public void End(string name)
    {
        name = LocalName(name);
        switch (name.ToLowerInvariant())
        {
            case "circle":
                Line($"circle {_cx},{_cy} {_cx},{_cy + _minor}");
                Pop();
                break;
            case "clippath": Line($"pop clip-path"); break;
            case "defs": Line($"pop defs"); break;
            case "desc":
                if (_text.Length > 0) Line($"# {_text.ToString()}");
                break;
            case "ellipse":
                Line($"ellipse {_cx},{_cy} {(_angle == 0.0 ? _major : _minor)},{(_angle == 0.0 ? _minor : _major)} 0,360");
                Pop();
                break;
            case "foreignobject" or "g": Pop(); break;
            case "image":
                if (_url is not null)
                {
                    if (!_url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) throw new MagickException($"external references are not allowed `{_url}'");
                    Line($"image Over {_x},{_y} {_boxWidth},{_boxHeight} \"{_url}\"");
                    _url = null;
                }
                Pop();
                break;
            case "line":
                Line($"line {_x1},{_y1} {_x2},{_y2}");
                Pop();
                break;
            case "lineargradient" or "radialgradient": Line($"pop gradient"); break;
            case "mask": Line($"pop mask"); break;
            case "pattern": Line($"pop pattern"); break;
            case "path":
                Line($"path \"{_vertices ?? ""}\"");
                _vertices = null;
                Pop();
                break;
            case "polygon" or "polyline":
                Line($"{name.ToLowerInvariant()} {Numbers(_vertices, percent: false)}");
                _vertices = null;
                Pop();
                break;
            case "rect": Rectangle(); break;
            case "stop":
            {
                string offset = Numbers(_offset, percent: true);
                int blank = offset.IndexOf(' ');
                if (blank >= 0) offset = offset[..blank];
                Line($"stop-color \"{_stopColor ?? "none"}\" {(offset.Length == 0 ? "100%" : offset)}");
                _offset = null;
                break;
            }
            case "style":
            {
                string[] tokens = Pairs(_text.ToString(), '{', '}');
                for (int i = 0; i < tokens.Length - 1; i += 2)
                {
                    Line($"push class \"{Escape(tokens[i].StartsWith('.') ? tokens[i][1..] : tokens[i])}\"");
                    Style(tokens[i + 1]);
                    Line($"pop class");
                }
                break;
            }
            case "svg": Pop(); break;
            case "symbol": Line($"pop symbol"); break;
            case "text":
                if (_text.Length > 0)
                {
                    string stripped = Strip(_text.ToString(), trim: true);
                    _text.Clear().Append(stripped);
                    WriteText(_textX, _textY);
                }
                Pop();
                break;
            case "tspan":
                if (_text.Length > 0) WriteText(_x, _y);
                Pop();
                break;
            case "title":
                if (_text.Length > 0) Title = _text.ToString();
                break;
            case "use":
                if (_x != 0.0 || _y != 0.0) Line($"translate {_x},{_y}");
                if (_url is not null) Line($"use \"url({_url})\"");
                Pop();
                break;
        }
        _text.Clear();
        (_cx, _cy, _major, _minor, _angle) = (0, 0, 0, 0, 0);
        (_x1, _y1, _x2, _y2) = (0, 0, 0, 0);
        _scale.RemoveAt(_scale.Count - 1);
    }

    private void Rectangle()
    {
        if (_radiusX == 0.0 && _radiusY == 0.0)
        {
            if (Math.Abs(_boxWidth - 1.0) < Quantum.Epsilon && Math.Abs(_boxHeight - 1.0) < Quantum.Epsilon) Line($"point {_x},{_y}");
            else Line($"rectangle {_x},{_y} {_x + _boxWidth},{_y + _boxHeight}");
            Pop();
            return;
        }
        if (_radiusX == 0.0) _radiusX = _radiusY;
        if (_radiusY == 0.0) _radiusY = _radiusX;
        Line($"roundRectangle {_x},{_y} {_x + _boxWidth},{_y + _boxHeight} {_radiusX},{_radiusY}");
        (_radiusX, _radiusY) = (0.0, 0.0);
        Pop();
    }
}
