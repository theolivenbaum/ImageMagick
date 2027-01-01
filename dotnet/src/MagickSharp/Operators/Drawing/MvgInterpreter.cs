using System.Globalization;

namespace MagickSharp.Operators.Drawing;

/// <summary>Runs Magick Vector Graphics text on an image: RenderMVGContent() of draw.c.</summary>
internal sealed class MvgInterpreter
{
    private const string DefinitionPrefix = "mvg:definition:";

    private readonly DrawSurface _surface;
    private readonly DrawInfo _base;
    private readonly int _depth;
    private readonly MvgReader _reader;
    private readonly Dictionary<string, string> _macros;
    private readonly Stack<DrawInfo> _parents = [];
    private readonly PrimitiveTracer _tracer = new();
    private readonly List<GradientStop> _stops = [];
    private DrawInfo _context;
    private Affine _current, _affine;
    private double _cursor;
    private PointD _lastText;
    private int _classDepth, _definitions, _symbols;

    private MvgInterpreter(DrawSurface surface, DrawInfo info, string text, int depth)
    {
        _surface = surface;
        _base = info;
        _depth = depth;
        _context = info.Clone();
        _reader = new MvgReader(text);
        _macros = FindMacros(text);
    }

    /// <summary>DrawImage(): draws <see cref="DrawInfo.Primitive"/>; the image gains an alpha channel.</summary>
    public static void Draw(Image image, DrawInfo info)
    {
        string text = info.Primitive ?? "";
        if (text.Length == 0) return;
        if (text.Length > 1 && text[0] == '@' && text[1] != '-') text = File.ReadAllText(text[1..]);
        Render(new DrawSurface(image), info, text, 0);
    }

    internal static void Render(DrawSurface surface, DrawInfo info, string text, int depth)
    {
        if (depth >= DrawInfo.MaxRecursionDepth) throw new MagickException("vector graphics nested too deeply");
        surface.Image.Attributes.Artifacts["mvg:vector-graphics"] = text;
        try { new MvgInterpreter(surface, info, text, depth).Run(); }
        finally { surface.Image.Settle(); }
    }

    private Dictionary<string, string> Artifacts => _surface.Image.Attributes.Artifacts;

    /// <summary>GetMVGMacros(): the bodies of named push/pop blocks.</summary>
    private static Dictionary<string, string> FindMacros(string text)
    {
        Dictionary<string, string> macros = new(StringComparer.Ordinal);
        if (!text.Contains("push", StringComparison.OrdinalIgnoreCase)) return macros;
        MvgReader r = new(text);
        while (!r.AtEnd)
        {
            string token = r.Next();
            if (token.Length == 0) break;
            if (!Is(token, "push")) continue;
            r.Next();
            if (r.Current != '"') continue;
            string name = r.Next();
            int start = r.Position, end = start, n = 1;
            MvgReader p = new(text, start);
            while (!p.AtEnd)
            {
                token = p.Next();
                if (token.Length == 0) break;
                if (Is(token, "pop"))
                {
                    end = p.Position - token.Length - 1;
                    n--;
                }
                if (Is(token, "push") && n++ >= DrawInfo.MaxRecursionDepth) throw new MagickException("vector graphics nested too deeply");
                if (n != 0 || end < start) continue;
                // The C code copies one character less than the length, which drops the separator before "pop".
                if (end > start) macros[name] = text[start..(end - 1)];
                break;
            }
        }
        return macros;
    }

    private static bool Is(string token, string word) => token.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static T Option<T>(string token) where T : struct, Enum =>
        OptionParser.TryEnum(token, out T v) ? v : throw MvgReader.Error(token);

    /// <param name="keyword">What the colour is for; the error names this, and a warning before it the colour.</param>
    private static PixelColor Color(string token, string keyword)
    {
        if (ColorParser.TryParse(token, out PixelColor c, out string rejected)) return c;
        Session.Notify($"unrecognized color `{rejected}'");
        throw MvgReader.Error(keyword);
    }

    private void Run()
    {
        while (!_reader.AtEnd)
        {
            int before = _reader.Position;
            string keyword = _reader.Next();
            if (keyword.Length == 0) break;
            if (keyword[0] == '#')
            {
                while (!_reader.AtEnd && _reader.Current != '\n') _reader.Position++;
                continue;
            }
            _current = _context.Affine;
            _affine = Affine.Identity;
            PrimitiveType type = Keyword(keyword, before);
            if (!_affine.IsIdentity) _context.Affine = _current.Compose(_affine);
            if (type == PrimitiveType.Undefined)
            {
                if (_reader.AtEnd && _stops.Count > 1)
                {
                    GradientPainter.Draw(_surface.Image,
                        _base.GradientType == GradientType.Radial ? GradientType.Radial : GradientType.Linear, _stops);
                    _surface.Opaque = false;
                }
                continue;
            }
            Primitive(type);
        }
    }

    /// <summary>Handles one keyword. Returns the primitive to trace, or Undefined when the keyword is complete.</summary>
    private PrimitiveType Keyword(string keyword, int start)
    {
        MvgReader r = _reader;
        DrawInfo c = _context;
        switch (keyword.ToLowerInvariant())
        {
            case ";": break;
            case "alpha": return PrimitiveType.Alpha;
            case "arc": return PrimitiveType.Arc;
            case "bezier": return PrimitiveType.Bezier;
            case "circle": return PrimitiveType.Circle;
            case "color": return PrimitiveType.Color;
            case "ellipse": return PrimitiveType.Ellipse;
            case "line": return PrimitiveType.Line;
            case "path": return PrimitiveType.Path;
            case "point": return PrimitiveType.Point;
            case "polyline": return PrimitiveType.Polyline;
            case "polygon": return PrimitiveType.Polygon;
            case "rectangle": return PrimitiveType.Rectangle;
            case "roundrectangle": return PrimitiveType.RoundRectangle;
            case "image":
                c.Compose = r.Next();
                return PrimitiveType.Image;
            case "text":
                _cursor = 0.0;
                return PrimitiveType.Text;
            case "affine":
                _affine.Sx = r.Number();
                _affine.Ry = r.ListNumber();
                _affine.Rx = r.ListNumber();
                _affine.Sy = r.ListNumber();
                _affine.Tx = r.ListNumber();
                _affine.Ty = r.ListNumber();
                break;
            case "border-color": c.BorderColor = Color(r.Next(), "border-color"); break;
            case "class": InsertClass(start); break;
            case "clip-path": ClipPath(); break;
            case "clip-rule" or "fill-rule": c.FillRule = Option<FillRule>(r.Next()); break;
            case "clip-units":
                if (Option<ClipUnits>(r.Next()) == ClipUnits.ObjectBoundingBox)
                {
                    _current = Affine.Identity;
                    _affine = new(_base.Bounds.X2, 0, 0, _base.Bounds.Y2, _base.Bounds.X1, _base.Bounds.Y1);
                }
                break;
            case "compliance": OptionParser.TryEnum(r.Next(), out c.Compliance); break;
            case "currentcolor" or "gradient-units" or "offset": r.Next(); break;
            case "decorate": c.Decorate = Option<TextDecoration>(r.Next()); break;
            case "density": c.Density = r.Next(); break;
            case "direction": c.Direction = Option<TextDirection>(r.Next()); break;
            case "encoding": r.Next(); break;
            case "fill":
            {
                string t = r.Next();
                if (c.ClipPath || Pattern(t, ref c.FillPattern)) break;
                c.Fill = Color(t, "fill");
                if (c.FillAlpha != Quantum.Range && (c.Compliance != Compliance.SVG || c.Fill.Alpha != 0))
                    c.Fill = c.Fill with { Alpha = c.FillAlpha };
                break;
            }
            case "fill-opacity":
            {
                if (c.ClipPath)
                {
                    r.Next();
                    break;
                }
                double o = r.Opacity();
                c.FillAlpha = c.Compliance == Compliance.SVG ? c.FillAlpha * o : Quantum.Range * o;
                c.Fill = Fade(c.Fill, c.FillAlpha, o);
                break;
            }
            case "stroke-opacity":
            {
                if (c.ClipPath)
                {
                    r.Next();
                    break;
                }
                double o = r.Opacity();
                c.StrokeAlpha = c.Compliance == Compliance.SVG ? c.StrokeAlpha * o : Quantum.Range * o;
                c.Stroke = Fade(c.Stroke, c.StrokeAlpha, o);
                break;
            }
            case "opacity":
            {
                if (c.ClipPath)
                {
                    r.Next();
                    break;
                }
                double o = r.Opacity();
                bool svg = c.Compliance == Compliance.SVG;
                c.FillAlpha = svg ? c.FillAlpha * o : Quantum.Range * o;
                c.StrokeAlpha = svg ? c.StrokeAlpha * o : Quantum.Range * o;
                // Outside SVG the stroke takes the opacity even when it was transparent.
                c.Fill = Fade(c.Fill, c.FillAlpha, o);
                c.Stroke = svg ? Fade(c.Stroke, c.StrokeAlpha, o) : c.Stroke with { Alpha = Quantum.Range * o, HasAlpha = true };
                break;
            }
            case "font":
            {
                string t = r.Next();
                if (c.Untrusted && t.AsSpan().ContainsAny("@/\\") || c.Untrusted && File.Exists(t)) throw new MagickException($"external references are not allowed `{t}'");
                c.Font = Is(t, "none") ? null : t;
                break;
            }
            case "font-size": c.PointSize = r.Number(); break;
            case "font-family": c.Family = r.Next(); break;
            case "font-stretch": c.Stretch = Option<FontStretch>(r.Next()); break;
            case "font-style": c.Style = Option<FontStyle>(r.Next()); break;
            case "font-weight": c.Weight = TypeCatalog.Weight(r.Next()); break;
            case "gravity": c.Gravity = GravityOption(r.Next()); break;
            case "interline-spacing": c.InterlineSpacing = r.Number(); break;
            case "interword-spacing" or "word-spacing": c.InterwordSpacing = r.Number(); break;
            case "kerning": c.Kerning = r.Number(); break;
            case "letter-spacing":
            {
                if (!new MvgReader(r.Peek()).AtNumber)
                {
                    r.Next();
                    break;
                }
                DrawInfo clone = c.Clone();
                clone.Text = " ";
                c.Kerning = AnnotatePainter.Measure(clone).Width * r.Number();
                break;
            }
            case "mask":
            {
                string t = r.Next();
                if (!_macros.TryGetValue(t, out string? path)) break;
                c.CompositeMask = null;
                c.CompositeMask = RenderMask(t, path, clip: false);
                if (c.Compliance != Compliance.SVG) _surface.SetCompositeMask(c.CompositeMask);
                break;
            }
            case "pop": Pop(); break;
            case "push": Push(); break;
            case "rotate":
            {
                double a = PrimitiveTracer.Radians(r.Number() % 360.0);
                _affine = new(Math.Cos(a), Math.Sin(a), -Math.Sin(a), Math.Cos(a), 0, 0);
                break;
            }
            case "scale": _affine = Affine.Identity with { Sx = r.Number(), Sy = r.ListNumber() }; break;
            case "skewx": _affine = Affine.Identity with { Ry = Math.Tan(PrimitiveTracer.Radians(r.Number() % 360.0)) }; break;
            case "skewy": _affine = Affine.Identity with { Rx = Math.Tan(PrimitiveTracer.Radians(r.Number() % 360.0)) }; break;
            case "translate":
                _affine = Affine.Identity with { Tx = r.Number(), Ty = r.ListNumber() };
                _cursor = 0.0;
                break;
            case "stop-color":
            {
                PixelColor color = Color(r.Next(), "stop-color");
                string t = r.Next();
                _stops.Add(new(color, (t.Contains('%') ? 0.01 : 1.0) * MvgReader.Value(t)));
                break;
            }
            case "stroke":
            {
                string t = r.Next();
                if (c.ClipPath || Pattern(t, ref c.StrokePattern)) break;
                c.Stroke = Color(t, "stroke");
                if (c.StrokeAlpha != Quantum.Range && (c.Compliance != Compliance.SVG || c.Stroke.Alpha != 0))
                    c.Stroke = c.Stroke with { Alpha = c.StrokeAlpha };
                break;
            }
            case "stroke-antialias": c.StrokeAntialias = Integer(r.Next()) != 0; break;
            case "stroke-dasharray": DashArray(); break;
            case "stroke-dashoffset": c.DashOffset = r.Number(); break;
            case "stroke-linecap": c.LineCap = Option<LineCap>(r.Next()); break;
            case "stroke-linejoin": c.LineJoin = Option<LineJoin>(r.Next()); break;
            case "stroke-miterlimit": c.MiterLimit = (ulong)Integer(r.Next()); break;
            case "stroke-width":
            {
                if (c.ClipPath)
                {
                    r.Next();
                    break;
                }
                string t = r.Next();
                double w = MvgReader.Value(t);
                c.StrokeWidth = w < 0.0 ? throw MvgReader.Error(t) : w;
                break;
            }
            case "text-align" or "text-anchor": c.Align = Option<TextAlign>(r.Next()); break;
            case "text-antialias": c.TextAntialias = Integer(r.Next()) != 0; break;
            case "text-undercolor": c.Undercolor = Color(r.Next(), "text-undercolor"); break;
            case "use":
            {
                string t = r.Next();
                if (!_macros.TryGetValue(t, out string? body)) break;
                _base.Budget.ChargeMacro(t);
                if (body.Length == 0) throw MvgReader.Error(t);
                Render(_surface, c.Clone(), body, _depth + 1);
                break;
            }
            case "viewbox":
                r.Number();
                r.ListNumber();
                r.ListNumber();
                r.ListNumber();
                break;
            default:
                throw MvgReader.Error(keyword);
        }
        return PrimitiveType.Undefined;
    }

    /// <summary>A new opacity replaces the colour's alpha; under SVG rules a transparent colour stays so.</summary>
    private PixelColor Fade(in PixelColor c, double alpha, double opacity)
    {
        if (c.Alpha != 0) return c with { Alpha = alpha, HasAlpha = true };
        return _context.Compliance == Compliance.SVG ? c with { HasAlpha = true }
            : c with { Alpha = (float)(Quantum.Range * opacity), HasAlpha = true };
    }

    private static Gravity GravityOption(string token) =>
        Is(token, "none") || Is(token, "forget") ? Gravity.Undefined : Option<Gravity>(token);

    private static long Integer(string token)
    {
        double v = MvgReader.Value(token, 0, out int end);
        return end == 0 ? 0 : (long)v;
    }

    private void DashArray()
    {
        MvgReader r = _reader;
        _context.DashPattern = null;
        if (!r.AtNumber)
        {
            r.Next();
            return;
        }
        MvgReader ahead = new(r.Text, r.Position);
        string token = ahead.Next();
        MvgReader.CheckListCharacter(token);
        if (token.StartsWith(',')) token = ahead.Next();
        int count = 0;
        for (; IsNumber(token); count++)
        {
            token = ahead.Next();
            if (token.StartsWith(',')) token = ahead.Next();
        }
        double[] dash = new double[2 * count + 2];
        for (int j = 0; j < count; j++)
        {
            dash[j] = r.ListNumber();
            if (dash[j] <= 0.0) throw new MagickException("dash length must be positive");
        }
        // An odd list is repeated to make dashes and gaps alternate.
        if ((count & 1) != 0) Array.Copy(dash, 0, dash, count, count);
        _context.DashPattern = dash;

        static bool IsNumber(string t)
        {
            MvgReader.Value(t, 0, out int end);
            return end != 0;
        }
    }

    private void InsertClass(int start)
    {
        MvgReader r = _reader;
        string t = r.Next();
        if (t.Length == 0 || t == ";") throw MvgReader.Error("class");
        if (_context.Id is { } id && Is(t, id)) return;
        foreach (DrawInfo parent in _parents) if (parent.Id is { } other && Is(t, other)) return;
        if (_classDepth++ >= DrawInfo.MaxRecursionDepth) throw new MagickException("vector graphics nested too deeply");
        if (!_context.Render || !_macros.TryGetValue(t, out string? body)) return;
        _context.Id = t;
        r.Text = string.Concat(r.Text.AsSpan(0, start), body, "\n", r.Text.AsSpan(r.Position));
        r.Position = start;
    }

    private void Pop()
    {
        string t = _reader.Next();
        switch (t.ToLowerInvariant())
        {
            case "class" or "clip-path" or "gradient" or "mask" or "pattern" or "": break;
            case "defs": _context.Render = --_definitions <= 0; break;
            case "symbol": _context.Render = --_symbols <= 0; break;
            case "graphic-context":
            {
                if (!_parents.TryPop(out DrawInfo? parent)) throw new MagickException($"unbalanced graphic context push-pop `{t}'");
                if (_context.ClipMask is { } mask && _context.Compliance != Compliance.SVG && !(parent.ClipMask is { } other && Is(mask, other)))
                    _surface.SetWriteMask(null);
                _context = parent;
                break;
            }
            default: throw MvgReader.Error(t);
        }
    }

    private void Push()
    {
        MvgReader r = _reader;
        string t = r.Next();
        switch (t.ToLowerInvariant())
        {
            case "": break;
            case "class":
                SkipTo("class");
                break;
            case "clip-path":
                r.Next();
                SkipTo("clip-path");
                break;
            case "defs":
                _definitions++;
                _context.Render = false;
                break;
            case "symbol":
                if (r.Current == '"') r.Next();
                _symbols++;
                _context.Render = false;
                break;
            case "mask": r.Next(); break;
            case "graphic-context":
                if (_parents.Count + 1 >= DrawInfo.MaxRecursionDepth) throw new MagickException("vector graphics nested too deeply");
                _parents.Push(_context);
                _context = _context.Clone();
                if (r.Current == '"') _context.Id = r.Next();
                break;
            case "gradient":
            {
                string name = r.Next(), type = r.Next();
                PointD a = new(r.Number(), r.ListNumber()), b = new(r.ListNumber(), r.ListNumber());
                if (Is(type, "radial"))
                {
                    string radius = r.Next();
                    MvgReader.CheckListCharacter(radius);
                    if (radius.StartsWith(',')) r.Next();
                }
                string body = SkipTo("gradient");
                a = _context.Affine.Transform(a);
                b = _context.Affine.Transform(b);
                Define(name, body, MvgReader.FormatG(Math.Max(Math.Abs(b.X - a.X + 1.0), 1.0)) + "x"
                    + MvgReader.FormatG(Math.Max(Math.Abs(b.Y - a.Y + 1.0), 1.0)));
                Artifacts[$"{DefinitionPrefix}{name}-type"] = type;
                break;
            }
            case "pattern":
            {
                string name = r.Next();
                r.Number();
                r.ListNumber();
                double width = Math.Floor(r.ListNumber() + 0.5), height = Math.Truncate(r.ListNumber() + 0.5);
                string size = string.Create(CultureInfo.InvariantCulture, $"{width:F0}x{height:F0}");
                Define(name, SkipTo("pattern"), size);
                break;
            }
            default: throw MvgReader.Error(t);
        }
    }

    private void Define(string name, string body, string size)
    {
        Artifacts[DefinitionPrefix + name] = body;
        Artifacts[$"{DefinitionPrefix}{name}-geometry"] = size;
    }

    /// <summary>Moves past "pop <paramref name="what"/>" and returns the text before it.</summary>
    private string SkipTo(string what)
    {
        MvgReader r = _reader;
        int start = r.Position;
        while (!r.AtEnd)
        {
            if (!Is(r.Next(), "pop") || !Is(r.Peek(), what)) continue;
            int end = r.Position;
            r.Next();
            // Four characters back from here is where the C code cuts: "pop" and its separator.
            return end - 4 > start ? r.Text[start..(end - 4)] : "";
        }
        throw MvgReader.Error("push " + what);
    }

    /// <summary>Paints a defined pattern or gradient into <paramref name="pattern"/>. False when there is none by that name.</summary>
    private bool Pattern(string name, ref Image? pattern)
    {
        if (!Artifacts.ContainsKey(DefinitionPrefix + name))
        {
            if (!_macros.TryGetValue(name, out string? alias)) return false;
            name = alias;
        }
        if (_depth + 1 >= DrawInfo.MaxRecursionDepth) throw new MagickException("vector graphics nested too deeply");
        if (!Artifacts.TryGetValue(DefinitionPrefix + name, out string? path)
            || !Artifacts.TryGetValue($"{DefinitionPrefix}{name}-geometry", out string? geometry)) return true;
        Rect size = default;
        Geometry.ParseRect(geometry, ref size);
        double area = (double)size.Width * size.Height;
        if (area > Math.Max((double)_surface.Image.Width * _surface.Image.Height, 67108864.0))
            throw new MagickException($"width or height exceeds limit `{name}'");
        _base.Budget.ChargeArea(name, area);
        Image tile = new(size.Width, size.Height, Colorspace.sRGB, hasAlpha: true);
        DrawInfo clone = _base.Clone();
        clone.FillPattern = clone.StrokePattern = null;
        if (Artifacts.TryGetValue($"{DefinitionPrefix}{name}-type", out string? type))
            OptionParser.TryEnum(type, out clone.GradientType);
        pattern = tile;
        if (path.Length > 0) Render(new DrawSurface(tile), clone, path, _depth + 2);
        return true;
    }

    private void ClipPath()
    {
        string t = _reader.Next();
        if (t.Length == 0) throw MvgReader.Error("clip-path");
        _context.ClipMask = t;
        if (!_macros.TryGetValue(t, out string? path)) return;
        if (_context.Compliance != Compliance.SVG) Artifacts[DefinitionPrefix + t] = path;
        _context.ClippingMask = RenderMask(t, path, clip: true);
        if (_context.Compliance != Compliance.SVG) _surface.SetWriteMask(_context.ClippingMask);
    }

    /// <summary>DrawClippingMask() and DrawCompositeMask(): 0 where the path paints, full range where it does not.</summary>
    private float[] RenderMask(string name, string path, bool clip)
    {
        Image image = _surface.Image;
        _base.Budget.ChargeArea(name, (double)image.Width * image.Height);
        using Image mask = new(image.Width, image.Height, Colorspace.sRGB, hasAlpha: true);
        DrawInfo clone = _context.Clone();
        clone.Fill = PixelColor.FromBytes(255, 255, 255);
        clone.Stroke = DrawInfo.TransparentBlack;
        clone.StrokeWidth = 0.0;
        if (clip)
        {
            clone.ClipMask = null;
            clone.ClipPath = true;
        }
        if (path.Length == 0) throw MvgReader.Error(name);
        Render(new DrawSurface(mask), clone, path, _depth + 2);
        float[] result = new float[image.Width * image.Height];
        ReadOnlySpan<float> pixels = mask.Pixels;
        for (int i = 0, k = mask.AlphaIndex; i < result.Length; i++, k += mask.Channels) result[i] = Quantum.Range - pixels[k];
        return result;
    }

    /// <summary>Reads a primitive's points and arguments, traces it and paints it.</summary>
    private void Primitive(PrimitiveType type)
    {
        MvgReader r = _reader;
        PrimitiveTracer t = _tracer;
        t.Offset = 0;
        int n = 0;
        bool tail = false;
        while (!r.AtEnd && r.AtNumber)
        {
            PointD point = new(r.Number(), r.ListNumber());
            if (r.Current == ',') r.Next();
            t.Offset = n;
            t.Ensure(1);
            t.Items[n++] = new PrimitiveInfo { Point = point, Primitive = type, Method = PaintMethod.Floodfill };
            tail = true;
        }
        t.Offset = 0;
        t.Ensure(n + 8);
        PrimitiveInfo[] items = t.Items;
        if (!tail) items[0] = default;
        items[0].Primitive = type;
        items[0].Method = PaintMethod.Floodfill;
        items[0].Coordinates = n;
        items[0].Closed = false;
        string? text = null;
        int end = n;
        PointD a = items[0].Point, b = items[1].Point, c = items[2].Point;
        switch (type)
        {
            case PrimitiveType.Point:
                Need(n == 1);
                items[0].Coordinates = 1;
                break;
            case PrimitiveType.Line:
                Need(n == 2);
                t.Line(0, a, b);
                break;
            case PrimitiveType.Rectangle:
                Need(n == 2);
                t.Rectangle(0, a, b);
                end = 5;
                break;
            case PrimitiveType.RoundRectangle:
                Need(n == 3 && !(c.X < 0.0) && !(c.Y < 0.0) && !(b.X - a.X < 0.0) && !(b.Y - a.Y < 0.0));
                t.RoundRectangle(a, b, c);
                end = t.Items[0].Coordinates;
                break;
            case PrimitiveType.Arc:
                Need(n == 3);
                t.Arc(a, b, c);
                end = t.Items[0].Coordinates;
                break;
            case PrimitiveType.Ellipse:
                Need(n == 3 && !(b.X < 0.0) && !(b.Y < 0.0));
                t.Ellipse(a, b, c);
                end = t.Items[0].Coordinates;
                break;
            case PrimitiveType.Circle:
                Need(n == 2);
                t.Circle(a, b);
                end = t.Items[0].Coordinates;
                break;
            case PrimitiveType.Polyline:
                Need(n >= 1);
                break;
            case PrimitiveType.Polygon:
                Need(n >= 3);
                items[n] = items[0];
                items[n].Coordinates = 0;
                items[0].Coordinates++;
                items[0].Closed = true;
                end = n + 1;
                break;
            case PrimitiveType.Bezier:
                Need(n >= 3);
                t.Bezier(n);
                end = t.Items[0].Coordinates;
                break;
            case PrimitiveType.Path:
                end = t.Path(r.Next());
                break;
            case PrimitiveType.Alpha or PrimitiveType.Color:
                Need(n == 1);
                items[0].Method = Option<PaintMethod>(r.Next());
                break;
            case PrimitiveType.Text:
            {
                Need(n == 1);
                text = r.Next();
                if (text == ",") text = r.Next();
                if (Math.Abs(_lastText.X - a.X) < Quantum.Epsilon && Math.Abs(_lastText.Y - a.Y) < Quantum.Epsilon)
                {
                    _lastText = a;
                    items[0].Point.X += _cursor;
                }
                else
                {
                    _lastText = a;
                    _cursor = 0.0;
                }
                if (_context.Compliance == Compliance.SVG)
                {
                    DrawInfo clone = _context.Clone();
                    clone.Text = text;
                    _cursor += AnnotatePainter.Measure(clone).Width;
                }
                else _cursor = 0.0;
                break;
            }
            case PrimitiveType.Image:
                Need(n == 2);
                text = r.Next();
                break;
        }
        items = t.Items;
        items[end].Primitive = PrimitiveType.Undefined;
        if (end == 0) return;

        Affine m = _context.Affine;
        ref Bounds box = ref _context.Bounds;
        for (int i = 0; i < end; i++)
        {
            PointD p = items[i].Point = m.Transform(items[i].Point);
            if (p.X < box.X1) box.X1 = p.X;
            if (p.Y < box.Y1) box.Y1 = p.Y;
            if (p.X > box.X2) box.X2 = p.X;
            if (p.Y > box.Y2) box.Y2 = p.Y;
            if (items[i].Primitive == PrimitiveType.Image) break;
        }
        if (!_context.Render) return;
        if (_context.ClipMask is { } mask && _parents.TryPeek(out DrawInfo? parent) && _context.Compliance != Compliance.SVG
            && !(parent.ClipMask is { } other && Is(mask, other)))
        {
            // The clip path follows the transform of each primitive, so it is painted again.
            if (_macros.TryGetValue(mask, out string? path)) Artifacts[DefinitionPrefix + mask] = path;
            else if (!Artifacts.TryGetValue(DefinitionPrefix + mask, out path)) throw MvgReader.Error(mask);
            _surface.SetWriteMask(RenderMask(mask, path, clip: true));
        }
        PrimitivePainter.Draw(_surface, _context, items.AsSpan(0, end + 1), text);

        void Need(bool condition)
        {
            if (!condition) throw MvgReader.Error(char.ToLowerInvariant(type.ToString()[0]) + type.ToString()[1..]);
        }
    }
}
