using System.Buffers;
using System.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>X11 pixmap, C source with a colormap of names (coders/xpm.c).</summary>
internal sealed class XpmCoder : IImageCoder
{
    private const string Symbols = " .XoO+@#$%&*=-;:>,<1234567890qwertyuipasdfghjklzxcvbnmMNBVCZASDFGHJKLPIUYTREWQ!~^/()_`'][{}|";
    private static readonly string[] Targets = ["c ", "g ", "g4 ", "m ", "b ", "s "];

    public IReadOnlyList<string> Formats { get; } = ["XPM", "PM", "PICON"];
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
        if (symbolic.Length > 2 && symbolic[0] == 's' && char.IsWhiteSpace(symbolic[1])) a.Properties["xpm:symbolic." + target] = CoderSupport.Text(symbolic[2..]);
        int grey = target.IndexOf("grey", StringComparison.Ordinal);
        return grey < 0 ? target : string.Concat(target.AsSpan(0, grey + 2), "a", target.AsSpan(grey + 3));
    }

    private static int Opacity(PixelColor[] map)
    {
        int at = -1;
        for (int i = 0; i < map.Length; i++) if (map[i].Alpha != Quantum.Opaque && (at < 0 || Math.Abs(map[i].Alpha) < Math.Abs(map[at].Alpha))) at = i;
        return at;
    }

    /// <summary>WritePICONImage(): at most 48x48 pixels in a few colours of its own, or grays.</summary>
    private static void WriteIcon(Image source, IBufferWriter<byte> output, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(source);
        Rect size = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta("48x48>", ref size);
        using Image icon = FormatSupport.Resize(image, size.Width, size.Height);
        bool gray = !"TrueColor".Equals(settings.Type, StringComparison.OrdinalIgnoreCase) && CoderSupport.IdentifyGray(image) != GrayKind.Color;
        using (Image colors = Swatch(gray ? Grays : Colors)) Quantization.Remap(icon, colors, BuiltinOperators.GetQuantizeSettings(settings));
        if (Quantization.HasColormap(icon)) Quantization.CompressColormap(icon);
        else ImageTypes.SetType(icon, ImageType.Palette, settings);
        bool transparent = icon.HasAlpha;
        using IndexedImage indexed = IndexedImage.ForWriter(icon) ?? throw new MagickException("image type not supported");
        int count = indexed.Count + (transparent ? 1 : 0);
        output.Write($"/* XPM */\nstatic const char *{FormatSupport.BaseIdentifier(source)}[] = {{\n/* columns rows colors chars-per-pixel */\n\"{icon.Width} {icon.Height} {count} 1\",\n");
        for (int i = 0; i < count; i++) output.Write($"\"{Symbols[i]} c {(i == indexed.Count ? "grey75" : XpmColors.NameOf(icon.Attributes.Colormap![i]))}\",\n");
        output.Write("/* pixels */\n");
        for (int y = 0; y < icon.Height; y++)
        {
            Span<byte> t = output.GetSpan(icon.Width + 4);
            int o = 0;
            t[o++] = (byte)'"';
            ReadOnlySpan<float> row = icon.Row(y);
            for (int x = 0; x < icon.Width; x++)
                t[o++] = (byte)Symbols[transparent && row[x * icon.Channels + icon.AlphaIndex] == 0f ? indexed.Count : indexed.Indices[y * icon.Width + x]];
            t[o++] = (byte)'"';
            if (y != icon.Height - 1) t[o++] = (byte)',';
            t[o++] = (byte)'\n';
            output.Advance(o);
        }
        output.Write("};\n");
    }

    private static ReadOnlySpan<uint> Colors =>
    [
        0x000000, 0x2f4f4f, 0x708090, 0x7e7e7e, 0xdcdcdc, 0xffffff, 0x000080, 0x0000ff, 0x1e90ff, 0x87ceeb,
        0xe6e6fa, 0x00ffff, 0x800080, 0xb22222, 0x2e8b57, 0x32cd32, 0x00ff00, 0x98fb98, 0xff00ff, 0xff0000,
        0xff6347, 0xffa500, 0xffd700, 0xffff00, 0xee82ee, 0xa0522d, 0xcd853f, 0xd2b48c, 0xf5deb3, 0xfffacd,
    ];

    private static ReadOnlySpan<uint> Grays =>
    [
        0x000000, 0x121212, 0x212121, 0x333333, 0x454545, 0x545454, 0x666666, 0x787878, 0x878787, 0x999999,
        0xababab, 0xbababa, 0xcccccc, 0xdedede, 0xededed, 0xffffff,
    ];

    /// <summary>One pixel of each colour.</summary>
    private static Image Swatch(ReadOnlySpan<uint> colors)
    {
        Image image = new(colors.Length, 1, Colorspace.sRGB, false);
        Span<float> t = image.MutableRow(0);
        for (int i = 0; i < colors.Length; i++) (t[3 * i], t[3 * i + 1], t[3 * i + 2]) = ((colors[i] >> 16) * 257f, (colors[i] >> 8 & 255) * 257f, (colors[i] & 255) * 257f);
        return image;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        if (format == "PICON")
        {
            WriteIcon(images[0], output, settings);
            return;
        }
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
            string color = i == opacity ? "None" : XpmColors.NameOf(image.Attributes.Colormap![i]);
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
