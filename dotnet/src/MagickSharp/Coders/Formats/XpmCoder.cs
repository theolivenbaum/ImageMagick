using System.Buffers;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>X11 pixmap, C source with a colormap of names (coders/xpm.c).</summary>
internal sealed class XpmCoder : IImageCoder
{
    private const string Symbols = " .XoO+@#$%&*=-;:>,<1234567890qwertyuipasdfghjklzxcvbnmMNBVCZASDFGHJKLPIUYTREWQ!~^/()_`'][{}|";
    private static readonly string[] Targets = ["c ", "g ", "g4 ", "m ", "b ", "s "];

    public IReadOnlyList<string> Formats { get; } = ["XPM", "PM"];
    public bool CanWrite => true;
    public string Name(ReadOnlySpan<byte> header) => "XPM";
    public bool Matches(ReadOnlySpan<byte> header) => header.Length >= 9 && Ascii.EqualsIgnoreCase(header.Slice(1, 7), "* XPM *"u8);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        // Everything outside of quotes is C syntax or comments.
        List<(int Start, int Length)> strings = [];
        int width = 0, height = 0, colors = 0, size = 0;
        for (int at = 0; at < s.Length;)
        {
            int open = s[at..].IndexOf((byte)'"');
            int stop = s[at..].IndexOf("\n};"u8);
            if (open < 0 || stop >= 0 && stop < open) break;
            at += open + 1;
            int close = s[at..].IndexOf((byte)'"');
            if (close < 0) throw CoderSupport.Truncated();
            if (size > 0) strings.Add((at, close));
            else
            {
                string[] p = CoderSupport.Latin1(s.Slice(at, Math.Min(close, 100))).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4 && int.TryParse(p[0], out width) && int.TryParse(p[1], out height) && int.TryParse(p[2], out colors)) _ = int.TryParse(p[3], out size);
                if (size is < 0 or > 3) break;
            }
            at += close + 1;
        }
        if (size is < 1 or > 3 || width <= 0 || height <= 0 || colors is <= 0 or > 65536) throw CoderSupport.Corrupt("improper image header");
        if (strings.Count < colors) throw CoderSupport.Corrupt("corrupt image");
        ImageAttributes a = new() { Depth = 1 };
        PixelColor[] map = new PixelColor[colors];
        Dictionary<int, int> keys = [];
        bool transparent = false;
        for (int i = 0; i < colors; i++)
        {
            ReadOnlySpan<byte> line = s.Slice(strings[i].Start, strings[i].Length);
            if (line.Length < size) throw CoderSupport.Corrupt("corrupt image");
            keys[Key(line, size)] = i;
            string target = ColorOf(CoderSupport.Latin1(line), size, a);
            if (target.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                transparent = true;
                map[i] = PixelColor.FromBytes(0, 0, 0, 0);
            }
            else if (!ColorParser.TryParse(target, out map[i])) throw CoderSupport.Corrupt("unrecognized colour");
            int digits = target.StartsWith('#') ? target.Length - 1 : 6;
            a.Depth = Math.Max(a.Depth, digits is 4 or 8 or 16 or 32 ? digits : 4 * digits / 3);
        }
        if (strings.Count - colors < height) throw CoderSupport.Corrupt("not enough pixel data");
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, transparent, data.Length, 1);
        image.Attributes = a;
        if (!transparent)
        {
            a.Colormap = map;
            a.StorageClass = StorageClass.Pseudo;
        }
        try
        {
            int n = image.Channels;
            for (int y = 0; y < height; y++)
            {
                (int start, int length) = strings[colors + y];
                if (length < (long)width * size) throw CoderSupport.Corrupt("not enough pixel data");
                ReadOnlySpan<byte> line = s.Slice(start, width * size);
                Span<float> t = image.MutableRow(y);
                int last = -1, index = 0;
                for (; line.Length > 0; line = line[size..], t = t[n..])
                {
                    int key = Key(line, size);
                    if (key != last && !keys.TryGetValue(last = key, out index)) throw CoderSupport.Corrupt("corrupt image");
                    PixelColor c = map[index];
                    (t[0], t[1], t[2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
                    if (n == 4) t[3] = (float)c.Alpha;
                }
            }
            return [image];
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static int Key(ReadOnlySpan<byte> s, int size) => size == 1 ? s[0] : size == 2 ? s[0] | s[1] << 8 : s[0] | s[1] << 8 | s[2] << 16;

    /// <summary>ParseXPMColor(): the best of the colour definitions of a line; also keeps its symbolic name.</summary>
    private static string ColorOf(string line, int size, ImageAttributes a)
    {
        int found = -1;
        foreach (string t in Targets)
        {
            for (int p = size; found < 0 && p < line.Length; p++) if (char.IsWhiteSpace(line[p - 1]) && string.CompareOrdinal(line, p, t, 0, t.Length) == 0) found = p;
            if (found >= 0) break;
        }
        if (found < 0) return "gray";
        while (found < line.Length && !char.IsWhiteSpace(line[found])) found++;
        string target = line[found..], symbolic = "";
        for (int p = 1; p + 1 < target.Length; p++)
        {
            if (!char.IsWhiteSpace(target[p - 1]) || char.IsWhiteSpace(target[p]) || !Array.Exists(Targets, t => t[0] == target[p] && t[1] == target[p + 1])) continue;
            symbolic = target[p..];
            target = target[..p];
            break;
        }
        target = target.Trim();
        if (symbolic.Length > 2 && symbolic[0] == 's' && char.IsWhiteSpace(symbolic[1])) a.Properties["xpm:symbolic." + target] = symbolic[2..];
        int grey = target.IndexOf("grey", StringComparison.Ordinal);
        return grey < 0 ? target : string.Concat(target.AsSpan(0, grey + 2), "a", target.AsSpan(grey + 3));
    }

    private static int Opacity(PixelColor[] map)
    {
        int at = -1;
        for (int i = 0; i < map.Length; i++) if (map[i].Alpha != Quantum.Opaque && (at < 0 || Math.Abs(map[i].Alpha) < Math.Abs(map[at].Alpha))) at = i;
        return at;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image image = CoderSupport.ToRgbCompatible(images[0]);
        if (ReferenceEquals(image, images[0])) image = image.Clone();
        try
        {
            ImageAttributes a = image.Attributes;
            IndexedImage? indexed = IndexedImage.ForWriter(image);
            int opacity = image.HasAlpha && indexed is not null ? Opacity(a.Colormap!) : -1;
            if (indexed is null || image.HasAlpha && opacity < 0)
            {
                indexed?.Dispose();
                ImageTypes.SetType(image, image.HasAlpha ? ImageType.PaletteBilevelAlpha : ImageType.Palette, settings);
                indexed = IndexedImage.ForWriter(image) ?? throw new MagickException("image type not supported");
                if (image.HasAlpha) opacity = Opacity(a.Colormap!);
            }
            using (indexed) Write(image, indexed, opacity, output, FormatSupport.BaseIdentifier(images[0]));
        }
        finally { image.Dispose(); }
    }

    private static void Write(Image image, IndexedImage indexed, int opacity, IBufferWriter<byte> output, string name)
    {
        int size = 1;
        for (int k = Symbols.Length; indexed.Count > k; k *= Symbols.Length) size++;
        output.Write($"/* XPM */\nstatic char *{name}[] = {{\n/* columns rows colors chars-per-pixel */\n\"{image.Width} {image.Height} {indexed.Count} {size} \",\n");
        byte[] symbols = new byte[indexed.Count * size];
        for (int i = 0; i < indexed.Count; i++)
        {
            for (int k = 0, v = i; k < size; k++, v /= Symbols.Length) symbols[i * size + k] = (byte)Symbols[v % Symbols.Length];
            string color = i == opacity ? "None" : XpmColors.NameOf(indexed.Colors[i]);
            string symbolic = image.Attributes.Properties.TryGetValue("xpm:symbolic." + color, out string? s) ? " s " + FormatSupport.Identifier(s) : "";
            output.Write($"\"{CoderSupport.Latin1(symbols.AsSpan(i * size, size))} c {color}{symbolic}\",\n");
        }
        output.Write("/* pixels */\n");
        for (int y = 0; y < image.Height; y++)
        {
            Span<byte> t = output.GetSpan(image.Width * size + 4);
            int o = 0;
            t[o++] = (byte)'"';
            foreach (byte index in indexed.Indices.AsSpan(y * image.Width, image.Width))
            {
                if (size == 1) t[o++] = symbols[index];
                else
                {
                    (t[o], t[o + 1]) = (symbols[2 * index], symbols[2 * index + 1]);
                    o += 2;
                }
            }
            t[o++] = (byte)'"';
            if (y != image.Height - 1) t[o++] = (byte)',';
            t[o++] = (byte)'\n';
            output.Advance(o);
        }
        output.Write("};\n");
    }
}
