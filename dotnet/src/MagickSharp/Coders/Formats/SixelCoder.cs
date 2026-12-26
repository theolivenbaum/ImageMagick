using System.Buffers;
using System.Buffers.Text;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>DEC SIXEL graphics (coders/sixel.c): bands of six rows, one pass for each colour.</summary>
internal sealed class SixelCoder : IImageCoder
{
    private const int PaletteSize = 1024;
    private const ushort Unset = 0xffff;

    public IReadOnlyList<string> Formats { get; } = ["SIXEL", "SIX"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h)
    {
        if (h.Length < 3) return false;
        if (h[0] == 0x90) h = h[1..];
        else if (h[0] == 0x1b && h[1] == 'P') h = h[2..];
        else return false;
        int q = h.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        while (q >= 0 && h[q] == ';')
        {
            h = h[(q + 1)..];
            q = h.IndexOfAnyExceptInRange((byte)'0', (byte)'9');
        }
        return q >= 0 && h[q] == 'q';
    }

    private static uint Rgb(int r, int g, int b) => (uint)((r & 255) | (g & 255) << 8 | (b & 255) << 16);
    private static uint Percent(int r, int g, int b) => Rgb((r * 255 + 50) / 100, (g * 255 + 50) / 100, (b * 255 + 50) / 100);

    private static uint[] DefaultPalette()
    {
        uint[] p = new uint[PaletteSize];
        ((ReadOnlySpan<uint>)[Percent(0, 0, 0), Percent(20, 20, 80), Percent(80, 13, 13), Percent(20, 80, 20), Percent(80, 20, 80), Percent(20, 80, 80),
            Percent(80, 80, 20), Percent(53, 53, 53), Percent(26, 26, 26), Percent(33, 33, 60), Percent(60, 26, 26), Percent(33, 60, 33), Percent(60, 33, 60),
            Percent(33, 60, 60), Percent(60, 60, 33), Percent(80, 80, 80)]).CopyTo(p);
        for (int i = 0; i < 216; i++) p[16 + i] = Rgb(i / 36 * 51, i / 6 % 6 * 51, i % 6 * 51);
        for (int i = 0; i < 24; i++) p[232 + i] = Rgb(i * 11, i * 11, i * 11);
        p.AsSpan(256).Fill(Rgb(255, 255, 255));
        return p;
    }

    /// <summary>The canvas while it grows. Pixels are colour numbers.</summary>
    private sealed class Canvas(int dataLength) : IDisposable
    {
        public ushort[] Pixels = Filled(512 * 512);
        public int Width = 512, Height = 512;

        private static ushort[] Filled(int size)
        {
            ushort[] p = ArrayPool<ushort>.Shared.Rent(size);
            p.AsSpan(0, size).Fill(Unset);
            return p;
        }

        public void Grow(long width, long height, bool exact)
        {
            long guard = Math.Max(dataLength, 4096), w = Width, h = Height;
            if (width > guard || height > guard) throw CoderSupport.Truncated();
            if (exact) (w, h) = (Math.Max(w, width), Math.Max(h, height));
            while (w < width) w *= 2;
            while (h < height) h *= 2;
            // The original has only its resource limits against small files that claim large images.
            if (w * h > (1L << 26) + 1024L * dataLength || w * h > Array.MaxLength / 4) throw new MagickException("width or height exceeds limit");
            ushort[] p = Filled((int)(w * h));
            for (int y = 0; y < Height; y++) Pixels.AsSpan(y * Width, Width).CopyTo(p.AsSpan((int)(y * w)));
            ArrayPool<ushort>.Shared.Return(Pixels);
            (Pixels, Width, Height) = (p, (int)w, (int)h);
        }

        public void Dispose() => ArrayPool<ushort>.Shared.Return(Pixels);
    }

    /// <summary>Reads numbers separated by semicolons; at most ten are kept. Returns their count.</summary>
    private static int Parameters(ReadOnlySpan<byte> s, ref int p, Span<int> values)
    {
        int n = 0;
        while (p < s.Length)
        {
            while (p < s.Length && s[p] is (byte)' ' or (byte)'\t') p++;
            if (p < s.Length && char.IsAsciiDigit((char)s[p]))
            {
                long v = 0;
                for (; p < s.Length && char.IsAsciiDigit((char)s[p]); p++) v = Math.Min(v * 10 + s[p] - '0', int.MaxValue);
                if (n < values.Length) values[n++] = (int)v;
                while (p < s.Length && s[p] is (byte)' ' or (byte)'\t') p++;
                if (p < s.Length && s[p] == ';') p++;
            }
            else if (p < s.Length && s[p] == ';')
            {
                if (n < values.Length) values[n++] = 0;
                p++;
            }
            else break;
        }
        return n;
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s.IndexOf((byte)0) is >= 0 and int zero) s = s[..zero];
        if (data.Length == 0) throw CoderSupport.Corrupt("improper image header");
        using Canvas canvas = new(data.Length);
        uint[] palette = DefaultPalette();
        Span<int> v = stackalloc int[10];
        v.Clear();
        long x = 0, y = 0, repeat = 1;
        int maxX = 0, maxY = 0, declaredWidth = 0, declaredHeight = 0, color = 0, maxColor = 2, n;
        bool transparent = false;
        for (int p = 0; p < s.Length;)
        {
            byte c = s[p], next = p + 1 < s.Length ? s[p + 1] : (byte)0;
            if (c == 0x90 || c == 0x1b && next == 'P')
            {
                p += c == 0x1b ? 2 : 1;
                n = Parameters(s, ref p, v);
                if (p >= s.Length || s[p] != 'q') continue;
                p++;
                transparent = n > 1 && v[1] == 1;
            }
            else if (c == 0x9c || c == 0x1b && next == '\\') break;
            else if (c == '"')
            {
                p++;
                n = Parameters(s, ref p, v);
                if (n > 2 && v[2] > 0) declaredWidth = v[2] & 0xffff;
                if (n > 3 && v[3] > 0) declaredHeight = v[3] & 0xffff;
                if (canvas.Width < declaredWidth || canvas.Height < declaredHeight) canvas.Grow(declaredWidth, declaredHeight, exact: true);
            }
            else if (c == '!')
            {
                p++;
                if (Parameters(s, ref p, v) > 0 && v[0] > 0) repeat = v[0];
            }
            else if (c == '#')
            {
                p++;
                n = Parameters(s, ref p, v);
                if (n > 0) color = Math.Min(v[0], PaletteSize - 1);
                if (n > 4 && v[1] is 1 or 2)
                {
                    v[2] = Math.Min(v[2], v[1] == 1 ? 360 : 100);
                    (v[3], v[4]) = (Math.Min(v[3], 100), Math.Min(v[4], 100));
                    palette[color] = v[1] == 1 ? FromHls(v[2] * 100 / 360, v[3], v[4]) : Percent(v[2], v[3], v[4]);
                }
            }
            else if (c is (byte)'$' or (byte)'-')
            {
                p++;
                x = 0;
                repeat = 1;
                if (c == '-') y += 6;
            }
            else if (c is >= (byte)'?' and <= 127)
            {
                p++;
                if (canvas.Width < x + repeat || canvas.Height < y + 6) canvas.Grow(x + repeat, y + 6, exact: false);
                maxColor = Math.Max(maxColor, color);
                int bits = c - '?', count = (int)repeat;
                for (int i = 0; i < 6; i++)
                {
                    if ((bits >> i & 1) == 0) continue;
                    int offset = (int)(y + i) * canvas.Width + (int)x;
                    if (count == 1) canvas.Pixels[offset] = (ushort)color;
                    else canvas.Pixels.AsSpan(offset, count).Fill((ushort)color);
                    maxX = Math.Max(maxX, (int)x + count - 1);
                    maxY = Math.Max(maxY, (int)y + i);
                }
                x += count;
                repeat = 1;
            }
            else p++;
        }
        return [Finish(canvas, Math.Max(maxX + 1, declaredWidth), Math.Max(maxY + 1, declaredHeight), palette, maxColor + 1, transparent)];
    }

    private static Image Finish(Canvas canvas, int width, int height, uint[] palette, int colors, bool transparent)
    {
        if (transparent)
        {
            transparent = false;
            for (int y = 0; y < height && !transparent; y++) transparent = canvas.Pixels.AsSpan(y * canvas.Width, width).Contains(Unset);
        }
        Image image = new(width, height, Colorspace.sRGB, transparent);
        PixelColor[] map = new PixelColor[colors + (transparent ? 1 : 0)];
        for (int i = 0; i < colors; i++) map[i] = PixelColor.FromBytes((byte)palette[i], (byte)(palette[i] >> 8), (byte)(palette[i] >> 16));
        if (transparent) map[colors] = new(0, 0, 0) { Alpha = 0 };
        image.Attributes.Colormap = map;
        image.Attributes.StorageClass = StorageClass.Pseudo;
        ushort missing = (ushort)(transparent ? colors : 0);
        RowParallel.ForRange(height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<ushort> s = canvas.Pixels.AsSpan(y * canvas.Width, width);
                Span<float> t = image.MutableRow(y);
                int n = image.Channels;
                foreach (ushort index in s)
                {
                    PixelColor c = map[index == Unset ? missing : index];
                    (t[0], t[1], t[2]) = ((float)c.Red, (float)c.Green, (float)c.Blue);
                    if (n == 4) t[3] = (float)c.Alpha;
                    t = t[n..];
                }
            }
        });
        return image;
    }

    private static uint FromHls(int hue, int lightness, int saturation)
    {
        if (saturation == 0)
        {
            int gray = lightness * 255 / 100;
            return Rgb(gray, gray, gray);
        }
        int high = lightness <= 50 ? (lightness * (100 + saturation) + 50) / 100 : lightness + saturation - (lightness * saturation + 50) / 100, low = 2 * lightness - high;
        return Rgb((Channel(hue) * 255 + 50) / 100, (Channel(hue - 33) * 255 + 50) / 100, (Channel(hue + 33) * 255 + 50) / 100);

        int Channel(int h)
        {
            if (h < 0) h += 100;
            if (h > 100) h -= 100;
            return h < 16 ? low + ((high - low) * h + 8) / 16 : h < 50 ? high : h < 66 ? low + ((high - low) * (66 - h) + 8) / 16 : low;
        }
    }

    // ---- writing

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        if (!ImageTypes.IsIndexed(image) || image.Attributes.Colormap!.Length > PaletteSize)
            ImageTypes.SetType(image, image.HasAlpha ? ImageType.PaletteBilevelAlpha : ImageType.Palette, settings);
        PixelColor[] map = image.Attributes.Colormap!;
        int key = -1;
        if (image.HasAlpha)
            for (int i = 0; i < map.Length; i++) if (map[i].Alpha != Quantum.Opaque && (key < 0 || map[i].Alpha < map[key].Alpha)) key = i;
        int width = image.Width, height = image.Height;
        ushort[] indices = ArrayPool<ushort>.Shared.Rent(CoderSupport.Size((long)width * height));
        try
        {
            FillIndices(image, map, key, indices);
            Encode(indices, width, height, map, key, output);
        }
        finally { ArrayPool<ushort>.Shared.Return(indices); }
    }

    private static void FillIndices(Image image, PixelColor[] map, int key, ushort[] indices)
    {
        int width = image.Width, n = image.Channels;
        if (IndexedImage.ForWriter(image) is { } indexed)
        {
            using (indexed) for (int i = 0; i < width * image.Height; i++) indices[i] = indexed.Indices[i];
        }
        else
        {
            Dictionary<(float, float, float, float), ushort> places = new(map.Length);
            for (int i = 0; i < map.Length; i++) places.TryAdd(((float)map[i].Red, (float)map[i].Green, (float)map[i].Blue, image.HasAlpha ? (float)map[i].Alpha : 0), (ushort)i);
            int last = image.ColorChannels - 1;
            for (int y = 0; y < image.Height; y++)
            {
                Cancellation.Check();
                ReadOnlySpan<float> p = image.Row(y);
                for (int x = 0; x < width; x++, p = p[n..])
                    indices[y * width + x] = places.GetValueOrDefault((p[0], p[Math.Min(1, last)], p[last], image.HasAlpha ? p[n - 1] : 0));
            }
        }
        if (key < 0) return;
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            ReadOnlySpan<float> p = image.Row(y);
            for (int x = 0; x < width; x++) if (p[x * n + n - 1] < Quantum.Range / 2) indices[y * width + x] = (ushort)key;
        }
    }

    /// <summary>A stretch of a band with pixels of one colour.</summary>
    private readonly record struct Node(int Color, int Left, int Right);

    private static void Encode(ushort[] pixels, int width, int height, PixelColor[] map, int key, IBufferWriter<byte> output)
    {
        Emitter e = new(output);
        e.Text(key >= 0 ? "\eP0;1;0q"u8 : "\eP0;0;0q"u8);
        e.Text("\"1;1;"u8); e.Number(width); e.Text(";"u8); e.Number(height);
        for (int i = 0; i < map.Length; i++)
        {
            e.Text("#"u8); e.Number(i); e.Text(";2;"u8);
            e.Number((Quantum.ToByte((float)map[i].Red) * 100 + 127) / 255); e.Text(";"u8);
            e.Number((Quantum.ToByte((float)map[i].Green) * 100 + 127) / 255); e.Text(";"u8);
            e.Number((Quantum.ToByte((float)map[i].Blue) * 100 + 127) / 255);
        }
        int colors = map.Length;
        byte[] masks = Zlib.Pool.Rent(CoderSupport.Size((long)colors * width));
        List<Node> nodes = [];
        List<int> next = [];
        bool[] used = new bool[colors];
        try
        {
            masks.AsSpan(0, colors * width).Clear();
            for (int top = 0; top < height; top += 6)
            {
                Cancellation.Check();
                for (int y = top; y < Math.Min(top + 6, height); y++)
                {
                    byte bit = (byte)(1 << (y - top));
                    ReadOnlySpan<ushort> row = pixels.AsSpan(y * width, width);
                    for (int x = 0; x < row.Length; x++)
                    {
                        int c = row[x];
                        if (c == key) continue;
                        masks[c * width + x] |= bit;
                        used[c] = true;
                    }
                }
                nodes.Clear();
                for (int c = 0; c < colors; c++) if (used[c]) FindNodes(masks.AsSpan(c * width, width), c, nodes);
                WriteBand(nodes, next, masks, width, ref e);
                for (int c = 0; c < colors; c++) if (used[c]) masks.AsSpan(c * width, width).Clear();
                used.AsSpan().Clear();
            }
        }
        finally { Zlib.Pool.Return(masks); }
        e.Text("\e\\"u8);
        e.Flush();
    }

    /// <summary>Splits a colour's part of a band at gaps of ten and more columns.</summary>
    private static void FindNodes(ReadOnlySpan<byte> mask, int color, List<Node> nodes)
    {
        int x = mask.IndexOfAnyExcept((byte)0);
        while (x >= 0)
        {
            int left = x, right;
            while (true)
            {
                int gap = mask[x..].IndexOf((byte)0);
                right = gap < 0 ? mask.Length : x + gap;
                if (gap < 0) break;
                int skip = mask[right..].IndexOfAnyExcept((byte)0);
                x = skip < 0 ? -1 : right + skip;
                if (skip is < 0 or >= 10) break;
            }
            nodes.Add(new(color, left, right));
            if (right == mask.Length) break;
        }
    }

    /// <summary>Each pass over the band takes the first stretch and then all that follow without going back.</summary>
    private static void WriteBand(List<Node> nodes, List<int> next, byte[] masks, int width, ref Emitter e)
    {
        nodes.Sort(static (a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Right != b.Right ? b.Right.CompareTo(a.Right) : a.Color.CompareTo(b.Color));
        next.Clear();
        for (int i = 0; i < nodes.Count; i++) next.Add(i + 1);
        int x = 0;
        for (int first = 0; first < nodes.Count;)
        {
            if (x > nodes[first].Left)
            {
                e.Text("$"u8);
                x = 0;
            }
            x = Put(nodes[first], x, ref e);
            first = next[first];
            for (int previous = -1, i = first; i < nodes.Count; i = next[i])
            {
                if (nodes[i].Left < x)
                {
                    previous = i;
                    continue;
                }
                x = Put(nodes[i], x, ref e);
                if (previous < 0) first = next[i];
                else next[previous] = next[i];
            }
        }
        e.Text("-"u8);

        int Put(Node node, int x, ref Emitter e)
        {
            e.Select(node.Color);
            if (node.Left > x) e.Run((byte)'?', node.Left - x);
            ReadOnlySpan<byte> mask = masks.AsSpan(node.Color * width + node.Left, node.Right - node.Left);
            foreach (byte m in mask) e.Run((byte)('?' + m), 1);
            e.EndRun();
            return node.Right;
        }
    }

    private ref struct Emitter(IBufferWriter<byte> output)
    {
        private Span<byte> _span = output.GetSpan(4096);
        private int _used, _count, _active = -1;
        private byte _pixel;

        private void Reserve(int n)
        {
            if (_used + n <= _span.Length) return;
            Flush();
            _span = output.GetSpan(4096);
        }

        public void Flush()
        {
            output.Advance(_used);
            _used = 0;
            _span = default;
        }

        public void Text(ReadOnlySpan<byte> s)
        {
            Reserve(s.Length);
            s.CopyTo(_span[_used..]);
            _used += s.Length;
        }

        public void Number(int v)
        {
            Reserve(11);
            Utf8Formatter.TryFormat(v, _span[_used..], out int n);
            _used += n;
        }

        public void Select(int color)
        {
            if (_active == color) return;
            Text("#"u8);
            Number(color);
            _active = color;
        }

        public void Run(byte pixel, int count)
        {
            if (pixel == _pixel) { _count += count; return; }
            EndRun();
            (_pixel, _count) = (pixel, count);
        }

        public void EndRun()
        {
            if (_count > 3)
            {
                Text("!"u8);
                Number(_count);
                Reserve(1);
                _span[_used++] = _pixel;
            }
            else if (_count > 0)
            {
                Reserve(3);
                _span.Slice(_used, _count).Fill(_pixel);
                _used += _count;
            }
            (_pixel, _count) = (0, 0);
        }
    }
}
