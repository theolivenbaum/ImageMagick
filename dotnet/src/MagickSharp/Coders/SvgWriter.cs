using System.Buffers;
using System.Globalization;
using System.Text;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>
/// WriteSVGImage(): turns the vector graphics that an image was drawn with into SVG, primitive by primitive. Like the
/// original it stops at the first primitive it does not know, and leaves out the ones that it has no element for.
/// An image without vector graphics is embedded as PNG.
/// </summary>
internal sealed class SvgWriter
{
    private const int MaxDepth = 600;

    private readonly StringBuilder _out = new();
    private readonly MvgReader _reader;
    private readonly List<PointD> _points = [];
    private Affine _affine = Affine.Identity;
    private string _type = "";
    private bool _active;
    private int _depth;

    private SvgWriter(string text) => _reader = new(text);

    public static string Convert(Image image, MagickSettings settings)
    {
        Dictionary<string, string> artifacts = image.Attributes.Artifacts;
        if ((settings.Option("SVG") ?? artifacts.GetValueOrDefault("SVG")) is { } ready) return ready;
        if (!artifacts.TryGetValue("mvg:vector-graphics", out string? text)) return Embed(image);
        SvgWriter w = new(text);
        w._out.Append($"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>\n<svg width=\"{image.Width}\" height=\"{image.Height}\" xmlns=\"http://www.w3.org/2000/svg\">\n");
        while (!w._reader.AtEnd && w.Next()) { }
        return w._out.Append("</svg>\n").ToString();
    }

    /// <summary>TraceSVGImage() of a build that cannot trace.</summary>
    private static string Embed(Image image)
    {
        using Image copy = image.Clone();
        ArrayBufferWriter<byte> png = new();
        ImageFile.Write([copy], png, "PNG");
        string base64 = System.Convert.ToBase64String(png.WrittenSpan);
        int w = image.Width, h = image.Height;
        StringBuilder b = new(base64.Length + base64.Length / 76 + 1024);
        b.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>\n<!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd\">\n");
        b.Append("<svg version=\"1.1\" id=\"Layer_1\" xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" x=\"0px\" y=\"0px\" ");
        b.Append(CultureInfo.InvariantCulture, $"width=\"{w}px\" height=\"{h}px\" viewBox=\"0 0 {w} {h}\" enable-background=\"new 0 0 {w} {h}\" xml:space=\"preserve\">");
        b.Append(CultureInfo.InvariantCulture, $"  <image id=\"image{image.Attributes.Scene}\" width=\"{w}\" height=\"{h}\" x=\"{image.Attributes.Page.X}\" y=\"{image.Attributes.Page.Y}\"\n    xlink:href=\"data:image/png;base64,");
        for (int i = 0; i < base64.Length; i += 76)
        {
            if (i > 0) b.Append('\n');
            b.Append(base64, i, Math.Min(76, base64.Length - i));
        }
        return b.Append("\" />\n</svg>\n").ToString();
    }

    private static string G(double v) => MvgReader.FormatG(v);

    private static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");

    private static string EscapeText(ReadOnlySpan<char> s) => s.ToString().Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private string Token() => _reader.Next();
    private string EscapedToken() => Escape(_reader.Next());
    private static double Value(string token) => MvgReader.Value(token, 0, out _);
    private double Number() => Value(_reader.Next());

    /// <summary>A number after an optional comma.</summary>
    private double NextNumber()
    {
        string t = _reader.Next();
        return Value(t.StartsWith(',') ? _reader.Next() : t);
    }

    /// <summary>IsPoint(): an integer starts here, as strtol() sees it.</summary>
    private static bool IsPoint(string s, int p)
    {
        while (p < s.Length && MvgReader.IsSpace(s[p])) p++;
        if (p < s.Length && s[p] is '+' or '-') p++;
        return p < s.Length && char.IsAsciiDigit(s[p]);
    }

    /// <summary>AffineToTransform(): ends the start tag that is open.</summary>
    private void CloseTag()
    {
        if (!_active) return;
        _active = false;
        const double e = Quantum.Epsilon;
        Affine a = _affine;
        bool moved = Math.Abs(a.Tx) >= e || Math.Abs(a.Ty) >= e, turned = Math.Abs(a.Rx) >= e || Math.Abs(a.Ry) >= e;
        bool scaled = Math.Abs(a.Sx - 1.0) >= e || Math.Abs(a.Sy - 1.0) >= e;
        string? transform = null;
        if (!moved && !turned) transform = scaled ? $"scale({G(a.Sx)},{G(a.Sy)})" : "";
        else if (!moved)
        {
            if (Math.Abs(a.Sx - a.Sy) < e && Math.Abs(a.Rx + a.Ry) < e && Math.Abs(a.Sx * a.Sx + a.Rx * a.Rx - 1.0) < 2 * e)
                transform = $"rotate({G(180.0 / Math.PI * Math.Atan2(a.Rx, a.Sx))})";
        }
        else if (!turned && !scaled) transform = $"translate({G(a.Tx)},{G(a.Ty)})";
        transform ??= $"matrix({G(a.Sx)} {G(a.Rx)} {G(a.Ry)} {G(a.Sy)} {G(a.Tx)} {G(a.Ty)})";
        _out.Append(transform.Length == 0 ? "\">\n" : $"\" transform=\"{transform}\">\n");
    }

    /// <summary>One keyword with its values; false to stop.</summary>
    private bool Next()
    {
        string keyword = Token();
        if (keyword.Length == 0) return false;
        if (keyword[0] == '#')
        {
            CloseTag();
            int end = _reader.Text.IndexOf('\n', _reader.Position);
            if (end < 0) end = _reader.Text.Length;
            _out.Append("<desc>").Append(Escape(keyword[1..])).Append(EscapeText(_reader.Text.AsSpan(_reader.Position, end - _reader.Position))).Append("</desc>\n");
            _reader.Position = end;
            return true;
        }
        keyword = keyword.ToLowerInvariant();
        switch (keyword)
        {
            case ";": break;
            case "affine": _affine = new(Number(), NextNumber(), NextNumber(), NextNumber(), NextNumber(), NextNumber()); break;
            case "angle": _affine.Rx = _affine.Ry = Number(); break;
            case "clip-path": _out.Append($"clip-path:url(#{EscapedToken()});"); break;
            case "clip-units": _out.Append($"clipPathUnits={EscapedToken()};"); break;
            case "compliance" or "gradient-units": Token(); break;
            case "decorate": _out.Append($"text-decoration:{EscapedToken()};"); break;
            case "clip-rule" or "fill" or "fill-rule" or "fill-opacity" or "font-family" or "font-stretch" or "font-style" or "font-size" or "font-weight" or "kerning" or "letter-spacing"
                or "stroke" or "stroke-antialias" or "stroke-dashoffset" or "stroke-linecap" or "stroke-linejoin" or "stroke-miterlimit" or "stroke-opacity" or "stroke-width" or "text-antialias":
                _out.Append($"{keyword}:{EscapedToken()};");
                break;
            case "stroke-dasharray":
            {
                if (!IsPoint(_reader.Text, _reader.Position))
                {
                    _out.Append($"stroke-dasharray:{EscapedToken()};");
                    break;
                }
                _out.Append("stroke-dasharray:");
                while (IsPoint(_reader.Peek(), 0)) _out.Append(EscapedToken()).Append(' ');
                _out.Append(';');
                break;
            }
            case "opacity": _out.Append($"opacity {EscapedToken()} "); break;
            case "rotate": _out.Append($"rotate({EscapedToken()}) "); break;
            case "skewx": _out.Append($"skewX({EscapedToken()}) "); break;
            case "skewy": _out.Append($"skewY({EscapedToken()}) "); break;
            case "scale": (_affine.Sx, _affine.Sy) = (Number(), NextNumber()); break;
            case "translate": (_affine.Tx, _affine.Ty) = (Number(), NextNumber()); break;
            case "stop-color":
            {
                string color = EscapedToken();
                _out.Append($"  <stop offset=\"{EscapedToken()}\" stop-color=\"{color}\" />\n");
                break;
            }
            case "viewbox":
                for (int i = 0; i < 3; i++) NextNumber();
                Token();
                break;
            case "pop": Pop(Token().ToLowerInvariant()); break;
            case "push": Push(); break;
            case "image":
                Token();
                return Primitive(keyword);
            case "alpha" or "arc" or "bezier" or "circle" or "color" or "ellipse" or "line" or "path" or "point" or "polyline" or "polygon" or "rectangle" or "roundrectangle" or "text" or "tspan":
                return Primitive(keyword);
            default:
                // Other words that start with "k" are passed over.
                return keyword[0] == 'k';
        }
        return true;
    }

    private void Pop(string what)
    {
        switch (what)
        {
            case "clip-path": _out.Append("</clipPath>\n"); break;
            case "defs" or "pattern" or "symbol": _out.Append($"</{what}>\n"); break;
            case "gradient": _out.Append($"</{_type}Gradient>\n"); break;
            case "graphic-context":
                if (--_depth < 0) throw new MagickException("unbalanced graphic context push/pop");
                _out.Append("</g>\n");
                break;
        }
    }

    private void Push()
    {
        string what = Token().ToLowerInvariant();
        // A quoted name is dropped here, so that the original takes the next word for the name. Kept as it is.
        if (_reader.Current == '"') Token();
        switch (what)
        {
            case "clip-path": _out.Append($"<clipPath id=\"{EscapedToken()}\">\n"); break;
            case "defs" or "symbol": _out.Append($"<{what}>\n"); break;
            case "gradient":
            {
                string name = EscapedToken();
                _type = EscapedToken();
                double x1 = Number(), y1 = NextNumber(), x2 = NextNumber(), y2 = NextNumber();
                if (_type.Equals("radial", StringComparison.OrdinalIgnoreCase))
                    _out.Append($"<{_type}Gradient id=\"{name}\" cx=\"{G(x1)}\" cy=\"{G(y1)}\" r=\"{G(NextNumber())}\" fx=\"{G(x2)}\" fy=\"{G(y2)}\">\n");
                else _out.Append($"<{_type}Gradient id=\"{name}\" x1=\"{G(x1)}\" y1=\"{G(y1)}\" x2=\"{G(x2)}\" y2=\"{G(y2)}\">\n");
                break;
            }
            case "graphic-context":
                if (++_depth == MaxDepth) throw new MagickException("vector graphics nested too deeply");
                CloseTag();
                _out.Append("<g style=\"");
                _active = true;
                break;
            case "pattern":
            {
                string name = EscapedToken();
                _out.Append($"<pattern id=\"{name}\" x=\"{G(Number())}\" y=\"{G(NextNumber())}\" width=\"{G(NextNumber())}\" height=\"{G(NextNumber())}\">\n");
                break;
            }
        }
    }

    private bool Primitive(string type)
    {
        _points.Clear();
        while (!_reader.AtEnd && IsPoint(_reader.Text, _reader.Position))
        {
            _points.Add(new(Number(), NextNumber()));
            if (_reader.Peek().StartsWith(',')) Token();
        }
        CloseTag();
        List<PointD> p = _points;
        switch (type)
        {
            case "line" when p.Count == 2: _out.Append($"  <line x1=\"{G(p[0].X)}\" y1=\"{G(p[0].Y)}\" x2=\"{G(p[1].X)}\" y2=\"{G(p[1].Y)}\"/>\n"); return true;
            case "rectangle" when p.Count == 2:
                _out.Append($"  <rect x=\"{G(p[0].X)}\" y=\"{G(p[0].Y)}\" width=\"{G(p[1].X - p[0].X)}\" height=\"{G(p[1].Y - p[0].Y)}\"/>\n");
                return true;
            case "roundrectangle" when p.Count == 3:
                _out.Append($"  <rect x=\"{G(p[0].X)}\" y=\"{G(p[0].Y)}\" width=\"{G(p[1].X - p[0].X)}\" height=\"{G(p[1].Y - p[0].Y)}\" rx=\"{G(p[2].X)}\" ry=\"{G(p[2].Y)}\"/>\n");
                return true;
            case "ellipse" when p.Count == 3: _out.Append($"  <ellipse cx=\"{G(p[0].X)}\" cy=\"{G(p[0].Y)}\" rx=\"{G(p[1].X)}\" ry=\"{G(p[1].Y)}\"/>\n"); return true;
            case "circle" when p.Count == 2:
                _out.Append($"  <circle cx=\"{G(p[0].X)}\" cy=\"{G(p[0].Y)}\" r=\"{G(double.Hypot(p[1].X - p[0].X, p[1].Y - p[0].Y))}\"/>\n");
                return true;
            case "polyline" when p.Count >= 2: Points(type); return true;
            case "polygon" when p.Count >= 3:
                p.Add(p[0]);
                Points(type);
                return true;
            case "path": _out.Append($"  <path d=\"{EscapedToken()}\"/>\n"); return true;
            case "text" or "tspan" when p.Count == 1:
                _out.Append($"  <text x=\"{G(p[0].X)}\" y=\"{G(p[0].Y)}\">{EscapeText(Token())}</text>\n");
                return true;
            case "image" when p.Count == 2:
                _out.Append($"  <image x=\"{G(p[0].X)}\" y=\"{G(p[0].Y)}\" width=\"{G(p[1].X)}\" height=\"{G(p[1].Y)}\" href=\"{EscapedToken()}\"/>\n");
                return true;
            // These have no element.
            case "alpha" or "color" when p.Count == 1: Token(); return true;
            case "point" when p.Count == 1: return true;
            case "arc" when p.Count == 3: return true;
            case "bezier" when p.Count >= 3: return true;
            default: return false;
        }
    }

    private void Points(string type)
    {
        string start = $"  <{type} points=\"";
        _out.Append(start);
        int length = start.Length;
        foreach (PointD p in _points)
        {
            string s = $"{G(p.X)},{G(p.Y)} ";
            length += s.Length;
            if (length >= 80)
            {
                _out.Append("\n    ");
                length = s.Length + 5;
            }
            _out.Append(s);
        }
        _out.Append("\"/>\n");
    }
}
