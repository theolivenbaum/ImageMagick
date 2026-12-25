using MagickSharp.Coders;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// Executes `magick`-style option lists: settings, operators, parentheses and image reads, strictly left to right as
/// ImageMagick 7 does.
/// </summary>
public sealed class CommandLine
{
    private readonly PipelineContext _context = new();
    private readonly Stack<(List<Image> Images, MagickSettings Settings)> _stack = new();

    public PipelineContext Context => _context;

    /// <summary>Applies options to images already in memory; the result replaces the list. Consumes the inputs.</summary>
    public static List<Image> Apply(IEnumerable<Image> images, ReadOnlySpan<string> tokens, MagickSettings? settings = null)
    {
        CommandLine c = new();
        c._context.Images = [.. images];
        if (settings is not null) c._context.Settings = settings;
        c.Run(tokens);
        foreach (Image i in c._context.Images) c._context.Settings.ApplyTo(i);
        return c._context.Images;
    }

    public void Run(ReadOnlySpan<string> tokens)
    {
        for (int i = 0; i < tokens.Length;)
        {
            string t = tokens[i++];
            switch (t)
            {
                case "(":
                    _stack.Push((_context.Images, _context.Settings.Clone()));
                    _context.Images = [];
                    continue;
                case ")":
                    if (_stack.Count == 0) throw new MagickException("unbalanced parenthesis");
                    (List<Image> outer, _) = _stack.Pop();
                    outer.AddRange(_context.Images);
                    _context.Images = outer;
                    continue;
            }
            if (t.Length < 2 || t[0] is not ('-' or '+') || !char.IsAsciiLetter(t[1]))
            {
                List<Image> read = ImageFile.ReadFile(t, _context.Settings);
                foreach (Image image in read) _context.Settings.ApplyToNew(image);
                _context.Images.AddRange(read);
                continue;
            }
            if (OperatorTable.Default.TryGet(t, out OperatorTable.Entry entry))
            {
                string[] args = Take(tokens, ref i, entry.ArgumentCount, t);
                foreach (Image image in _context.Images) _context.Settings.ApplyTo(image);
                entry.Run(_context, new OperatorArguments(t, args, _context.Settings));
                continue;
            }
            if (ListOperators(t, tokens, ref i)) continue;
            int count = SettingParser.Apply(_context.Settings, t, tokens[i..]);
            if (count < 0) throw new MagickException($"unrecognized option '{t}'");
            i += count;
        }
        if (_stack.Count != 0 && tokens.Length > 0) throw new MagickException("unbalanced parenthesis");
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
            case "+clone":
            {
                List<Image> from = l.Count > 0 || _stack.Count == 0 ? l : _stack.Peek().Images;
                if (from.Count == 0) throw new MagickException("no images to clone");
                l.Add(from[^1].Clone());
                return true;
            }
            case "-clone":
            {
                List<Image> from = _stack.Count > 0 ? _stack.Peek().Images : l;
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
