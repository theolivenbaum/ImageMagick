using MagickSharp.Coders;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp;

/// <summary>
/// Executes `magick`-style option lists: settings, operators, parentheses and image reads, strictly left to right as
/// ImageMagick 7 does.
/// </summary>
public sealed class CommandLine
{
    private readonly PipelineContext _context = new();
    private readonly Stack<List<Image>> _stack = new();
    private readonly Stack<MagickSettings> _settings = new();

    /// <summary>-respect-parenthesis: parentheses then also bracket settings, as braces always do.</summary>
    private bool BracketsSettings => (_context.Settings.Option("respect-parentheses") ?? _context.Settings.Option("respect-parenthesis")) == "true";

    public PipelineContext Context => _context;

    /// <summary>Applies options to images already in memory; the result replaces the list. Consumes the inputs.</summary>
    public static List<Image> Apply(IEnumerable<Image> images, ReadOnlySpan<string> tokens, MagickSettings? settings = null)
    {
        CommandLine c = new();
        c._context.Images = [.. images];
        if (settings is not null) c._context.Settings = settings;
        c.Run(tokens);
        c.Synchronize();
        return c._context.Images;
    }

    /// <summary>
    /// The `magick` program: options, then the output. Also "magick identify FILE..." and "magick montage". Returns the exit code.
    /// </summary>
    public static int Main(ReadOnlySpan<string> arguments, Stream output, TextWriter errors)
    {
        CommandLine c = new();
        c._context.Settings.StandardOutput = output;
        try
        {
            if (arguments.Length > 0 && arguments[0].Equals("identify", StringComparison.OrdinalIgnoreCase)) c.Identify(arguments[1..]);
            else if (arguments.Length > 0 && arguments[0].Equals("-list", StringComparison.OrdinalIgnoreCase)) c.List(arguments[1..]);
            else if (arguments.Length > 2 && arguments[0].Equals("montage", StringComparison.OrdinalIgnoreCase))
            {
                c._context.Images = MontageCommand.Run(arguments[1..^1]);
                c.Write(arguments[^1]);
            }
            else
            {
                if (arguments.Length < 2) throw new MagickException("an input and an output are required");
                c.Run(arguments[..^1]);
                c.Synchronize();
                c.Write(arguments[^1]);
            }
            return 0;
        }
        catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException)
        {
            errors.WriteLine($"magick-sharp: {e.Message}");
            return 1;
        }
        finally { foreach (Image i in c._context.Images) i.Dispose(); }
    }

    /// <summary>-list NAME, for now only of fonts.</summary>
    private void List(ReadOnlySpan<string> arguments)
    {
        if (arguments.Length == 0) throw new MagickException("option requires an argument '-list'");
        if (!arguments[0].Equals("font", StringComparison.OrdinalIgnoreCase)) throw new MagickException($"-list {arguments[0]} is not supported");
        Print(TypeCatalog.List());
    }

    /// <summary>Reads each file and describes its images, by -format or one line each.</summary>
    private void Identify(ReadOnlySpan<string> arguments)
    {
        for (int i = 0; i < arguments.Length;)
        {
            string t = arguments[i++];
            if (IsOption(t))
            {
                if (Operates(t)) throw new MagickException($"'{t}' is not supported by identify");
                i += Set(t, arguments[i..]);
                continue;
            }
            List<Image> images = ImageFile.ReadFile(t, _context.Settings);
            int number = 0;
            foreach (Image image in images)
            {
                _context.Settings.ApplyTo(image);
                if (image.Attributes.Scene == 0) image.Attributes.Scene = number++;
                Print(Describe(image, images));
            }
            foreach (Image image in images) image.Dispose();
        }
    }

    private static bool Operates(string option) => OperatorTable.Default.TryGet(option, out _);

    private string Describe(Image image, IReadOnlyList<Image> list)
        => _context.Settings.Option("format") is { } format ? PropertyText.Interpret(format, image, _context.Settings, list)
            : ImageFile.Identify(image, list.Count, _context.Settings);

    private void Print(string text) => _context.Settings.StandardOutput.Write(System.Text.Encoding.UTF8.GetBytes(text));

    private void Write(string target)
    {
        if (_context.Images.Count > 0) ImageFile.WriteFile(_context.Images, target, _context.Settings);
        else if (!target.Equals("null:", StringComparison.OrdinalIgnoreCase)) throw new MagickException($"no images for write '{target}'");
    }

    /// <summary>
    /// SyncImagesSettings(): every option first applies the settings to the images present. That is when -page reaches
    /// them, once.
    /// </summary>
    private void Synchronize()
    {
        foreach (Image image in _context.Images) _context.Settings.ApplyTo(image);
        if (_context.Images.Count > 0) _context.Settings.PendingPage = null;
    }

    private static bool IsOption(string token) => token.Length >= 2 && token[0] is '-' or '+' && token.Length >= 2 && char.IsAsciiLetter(token[1]);

    private int Set(string option, ReadOnlySpan<string> rest)
    {
        int count = SettingParser.Apply(_context.Settings, option, rest);
        return count >= 0 ? count : throw new MagickException($"unrecognized option '{option}'");
    }

    public void Run(ReadOnlySpan<string> tokens)
    {
        for (int i = 0; i < tokens.Length;)
        {
            string t = tokens[i++];
            Synchronize();
            switch (t)
            {
                case "(":
                    if (_stack.Count >= 512) throw new MagickException("parenthesis nested too deeply");
                    _stack.Push(_context.Images);
                    _context.Images = [];
                    if (BracketsSettings) _settings.Push(_context.Settings.Clone());
                    continue;
                case ")":
                    if (_stack.Count == 0) throw new MagickException("unbalanced parenthesis");
                    List<Image> outer = _stack.Pop();
                    outer.AddRange(_context.Images);
                    _context.Images = outer;
                    if (BracketsSettings && _settings.Count > 0) _context.Settings = _settings.Pop();
                    continue;
                case "{":
                    if (_settings.Count >= 512) throw new MagickException("curly braces nested too deeply");
                    _settings.Push(_context.Settings.Clone());
                    continue;
                case "}":
                    if (_settings.Count == 0) throw new MagickException("unbalanced curly braces");
                    _context.Settings = _settings.Pop();
                    continue;
            }
            if (!IsOption(t))
            {
                _context.Images.AddRange(ImageFile.ReadFile(t, _context.Settings));
                continue;
            }
            if (OperatorTable.Default.TryGet(t, out OperatorTable.Entry entry))
            {
                string[] args = Take(tokens, ref i, entry.ArgumentCount, t);
                if (t is "-distort" or "+distort" or "-function" or "-sparse-color" && args.Any(static a => a.Contains('%'))) RunInterpreted(entry, t, args);
                else entry.Run(_context, new OperatorArguments(t, args, _context.Settings));
                continue;
            }
            if (ListOperators(t, tokens, ref i)) continue;
            i += Set(t, tokens[i..]);
        }
        if (_stack.Count != 0 && tokens.Length > 0) throw new MagickException("unbalanced parenthesis");
    }

    /// <summary>For operators whose arguments may hold percent escapes, which can differ from image to image.</summary>
    private void RunInterpreted(OperatorTable.Entry entry, string option, string[] args)
    {
        List<Image> images = _context.Images, result = [];
        foreach (Image image in images)
        {
            PipelineContext one = new() { Images = [image], Settings = _context.Settings };
            entry.Run(one, new OperatorArguments(option, Array.ConvertAll(args, a => PropertyText.Interpret(a, image, one.Settings, images)), one.Settings));
            result.AddRange(one.Images);
        }
        _context.Images = result;
    }

    /// <summary>-set and +set (a null value).</summary>
    private void SetProperty(string key, string? value)
    {
        List<Image> images = _context.Images;
        MagickSettings settings = _context.Settings;
        key = PropertyText.Interpret(key, images.FirstOrDefault(), settings, images);
        if (key.StartsWith("registry:", StringComparison.OrdinalIgnoreCase)) return;
        if (Is("option:", out string name))
        {
            foreach (Image image in images) image.Attributes.Artifacts.Remove(name);
            if (value is null) settings.Options.Remove(name);
            else settings.Options[name] = PropertyText.Interpret(value, images.FirstOrDefault(), settings, images);
            return;
        }
        foreach (Image image in images)
        {
            string? text = value is null ? null : PropertyText.Interpret(value, image, settings, images);
            if (Is("artifact:", out name))
            {
                image.Attributes.Artifacts.Remove(name);
                if (text is not null) image.Attributes.Artifacts[name] = text;
            }
            else
            {
                _ = Is("property:", out name);
                ImageProperties.Set(image, name, text);
            }
        }

        bool Is(string prefix, out string rest)
        {
            bool match = key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            rest = match ? key[prefix.Length..] : key;
            return match;
        }
    }

    private static string[] Take(ReadOnlySpan<string> tokens, ref int i, int count, string option)
    {
        if (count == 0) return [];
        if (i + count > tokens.Length) throw new MagickException($"option requires an argument '{option}'");
        string[] args = tokens.Slice(i, count).ToArray();
        i += count;
        return args;
    }

    private bool ListOperators(string t, ReadOnlySpan<string> tokens, ref int i)
    {
        List<Image> l = _context.Images;
        switch (t.ToLowerInvariant())
        {
            case "-set": case "+set":
            {
                string[] p = Take(tokens, ref i, t[0] == '+' ? 1 : 2, t);
                SetProperty(p[0], p.Length > 1 ? p[1] : null);
                return true;
            }
            case "-write": case "+write": Write(Take(tokens, ref i, 1, t)[0]); return true;
            case "-read": l.AddRange(ImageFile.ReadFile(Take(tokens, ref i, 1, t)[0], _context.Settings)); return true;
            case "-print":
                Print(PropertyText.Interpret(Take(tokens, ref i, 1, t)[0], l.FirstOrDefault(), _context.Settings, l));
                return true;
            case "-identify": foreach (Image x in l) Print(Describe(x, l)); return true;
            case "+clone":
            {
                List<Image> from = l.Count > 0 || _stack.Count == 0 ? l : _stack.Peek();
                if (from.Count == 0) throw new MagickException("no images to clone");
                l.Add(from[^1].Clone());
                return true;
            }
            case "-clone":
            {
                List<Image> from = _stack.Count > 0 ? _stack.Peek() : l;
                foreach (int k in SceneList(Take(tokens, ref i, 1, t)[0], from.Count)) l.Add(from[k].Clone());
                return true;
            }
            case "+delete": case "-delete":
            {
                HashSet<int> drop = t[0] == '+' ? [l.Count - 1] : [.. SceneList(Take(tokens, ref i, 1, t)[0], l.Count)];
                _context.ReplaceImages(l.Where((_, k) => !drop.Contains(k)).ToList());
                return true;
            }
            case "+duplicate": l.Add(l[^1].Clone()); return true;
            case "-duplicate":
            {
                string[] p = Take(tokens, ref i, 1, t)[0].Split(',', 2);
                int[] which = p.Length > 1 ? [.. SceneList(p[1], l.Count)] : [l.Count - 1];
                for (int n = OptionParser.Integer(p[0]); n > 0; n--) foreach (int k in which) l.Add(l[k].Clone());
                return true;
            }
            case "+swap": case "-swap":
            {
                int a = l.Count - 1, b = l.Count - 2;
                if (t[0] == '-')
                {
                    double[] v = OptionParser.Numbers(Take(tokens, ref i, 1, t)[0]);
                    a = (int)v[0]; b = v.Length > 1 ? (int)v[1] : -1;
                    if (a < 0) a += l.Count;
                    if (b < 0) b += l.Count;
                }
                if ((uint)a >= l.Count || (uint)b >= l.Count) throw new MagickException("no such image");
                (l[a], l[b]) = (l[b], l[a]);
                return true;
            }
            case "-reverse": l.Reverse(); return true;
            case "+insert": case "-insert":
            {
                int at = t[0] == '+' ? 0 : OptionParser.Integer(Take(tokens, ref i, 1, t)[0]);
                Image x = l[^1];
                l.RemoveAt(l.Count - 1);
                if (at < 0) at += l.Count + 1;
                l.Insert(Math.Clamp(at, 0, l.Count), x);
                return true;
            }
            case "+repage": foreach (Image x in l) x.Attributes.Page = default; return true;
            case "-repage":
            {
                string g = Take(tokens, ref i, 1, t)[0];
                foreach (Image x in l)
                {
                    Rect r = default;
                    GeometryFlags f = Geometry.ParseRect(g, ref r);
                    Rect page = x.Attributes.Page;
                    if ((f & GeometryFlags.Width) != 0)
                    {
                        if ((f & GeometryFlags.Height) == 0) r.Height = r.Width;
                        page.Width = r.Width;
                        page.Height = r.Height;
                    }
                    if ((f & GeometryFlags.Aspect) != 0)
                    {
                        page.X += r.X;
                        page.Y += r.Y;
                    }
                    else
                    {
                        if ((f & GeometryFlags.X) != 0)
                        {
                            page.X = r.X;
                            if (page.Width == 0 && r.X > 0) page.Width = x.Width + r.X;
                        }
                        if ((f & GeometryFlags.Y) != 0)
                        {
                            page.Y = r.Y;
                            if (page.Height == 0 && r.Y > 0) page.Height = x.Height + r.Y;
                        }
                    }
                    x.Attributes.Page = page;
                }
                return true;
            }
            default: return false;
        }
    }

    /// <summary>Parses "0,2-4,-1".</summary>
    internal static IEnumerable<int> SceneList(string text, int count)
    {
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int dash = part.IndexOf('-', 1);
            int a = int.Parse(dash < 0 ? part : part[..dash]), b = dash < 0 ? a : int.Parse(part[(dash + 1)..]);
            if (a < 0) a += count;
            if (b < 0) b += count;
            if ((uint)a >= count || (uint)b >= count) throw new MagickException($"no such image '{text}'");
            for (int k = a; ; k += a <= b ? 1 : -1) { yield return k; if (k == b) break; }
        }
    }
}
