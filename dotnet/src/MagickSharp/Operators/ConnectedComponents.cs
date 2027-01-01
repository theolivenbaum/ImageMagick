using System.Buffers;
using System.Globalization;
using System.Text;

namespace MagickSharp.Operators;

/// <summary>One connected area. Metrics are in the order in which their thresholds were asked for.</summary>
public sealed record ConnectedObject(int Id, Rect Bounds, double CentroidX, double CentroidY, double Area, PixelColor Color,
    IReadOnlyList<(string Name, double Value)> Metrics);

/// <summary>
/// ConnectedComponentsImage() of MagickCore/vision.c: labels areas of equal colour (within -fuzz), then merges the unwanted
/// ones into the neighbour with the longest common border. Options are artifacts "connected-components:…".
/// </summary>
public static class ConnectedComponents
{
    private const string Prefix = "connected-components:";
    private const int MaxObjects = 65536;

    private struct Item
    {
        public int Id, Left, Top, Right, Bottom;
        public double Area, X, Y, Red, Green, Blue, Black, Alpha;
        public int Census;
        public bool Merge;

        public readonly int Width => Right - Left + 1;
        public readonly int Height => Bottom - Top + 1;
    }

    private enum Metric { Perimeter, Circularity, Diameter, MajorAxis, MinorAxis, Eccentricity, Angle }

    /// <summary>
    /// Replaces the image by its labels as gray values, or by mean colours. With 4 as <paramref name="connectivity"/> only
    /// horizontal and vertical neighbours connect, with 8 diagonal ones as well.
    /// </summary>
    /// <param name="objects">Receives the remaining objects, sorted.</param>
    /// <exception cref="MagickException">There are more than 65536 objects.</exception>
    public static void Apply(Image image, int connectivity, out List<ConnectedObject> objects)
        => Run(image, connectivity, list: true, out objects);

    /// <summary>The operator: writes the list of objects to <paramref name="output"/> if "verbose" is set.</summary>
    internal static void Apply(Image image, int connectivity, TextWriter output, int precision)
    {
        bool verbose = Flag(image, "verbose");
        bool header = !Flag(image, "exclude-header"), ids = !Flag(image, "exclude-ids");
        Run(image, connectivity, verbose, out List<ConnectedObject> objects);
        if (!verbose) return;
        StringBuilder s = new();
        if (header)
        {
            s.Append("Objects (").Append(ids ? "id: " : "").Append("bounding-box centroid area mean-color");
            if (objects.Count > 0) foreach ((string name, _) in objects[0].Metrics) s.Append(' ').Append(name);
            s.Append("):\n");
        }
        foreach (ConnectedObject o in objects)
        {
            s.Append("  ");
            if (ids) s.Append(CultureInfo.InvariantCulture, $"{o.Id}: ");
            s.Append(CultureInfo.InvariantCulture, $"{o.Bounds.Width}x{o.Bounds.Height}+{o.Bounds.X}+{o.Bounds.Y} ");
            s.Append(CFormat.Fixed(o.CentroidX, 1)).Append(',').Append(CFormat.Fixed(o.CentroidY, 1)).Append(' ');
            s.Append(CFormat.G(o.Area, precision)).Append(' ').Append(ColorTuple.Format(o.Color, precision));
            foreach ((_, double value) in o.Metrics) s.Append(' ').Append(CFormat.G(value, precision));
            s.Append('\n');
        }
        output.Write(s);
    }

    private static string? Option(Image image, string name) => image.Attributes.Artifacts.GetValueOrDefault(Prefix + name);
    private static bool Flag(Image image, string name) => Option(image, name)?.ToLowerInvariant() is "true" or "on" or "yes" or "1";

    private static void Run(Image image, int connectivity, bool list, out List<ConnectedObject> objects)
    {
        objects = [];
        int width = image.Width, height = image.Height;
        long size = (long)width * height;
        if (size > Array.MaxLength) throw new MagickException("-connected-components: image too large");
        int[] labels = ArrayPool<int>.Shared.Rent((int)size);
        try
        {
            Link(image, connectivity > 4, labels);
            Span<Item> items = Collect(image, labels, out int background);
            List<(string Name, double[] Values)> metrics = [];
            Select(image, labels, items, background, metrics);
            Merge(labels, items, background, width, height, connectivity > 4);
            if (list) objects = Report(image, labels, items, metrics);
            // The result holds the numbers of the objects, and nothing in its meta channels.
            // Rows of indexes go through a buffer that leaves the masks empty, and only then come the colours. An empty write
            // mask protects nothing. (An empty composite mask protects everything, but then the first pass shows, where the
            // original's colours depend on how rows are given to threads.)
            if (image.IsMasked)
            {
                image.LoseMetaUnderMask(pixels: true);
                image.Synchronize();
            }
            else for (int m = 0; m < image.MetaChannels; m++) image.MutableMetaPixels(m).Clear();
            if (image.Masks is { Active: true } masks) image.Masks = masks.Unwritten() with { Composite = null };
            Paint(image, labels, items, Flag(image, "mean-color"));
        }
        finally { ArrayPool<int>.Shared.Return(labels); }
    }

    /// <summary>Union-find over pixels: afterwards every entry leads to the first pixel of its area.</summary>
    private static void Link(Image image, bool diagonal, int[] parent)
    {
        int width = image.Width, height = image.Height;
        // Bits: 1 left, 2 above, 4 above left, 8 above right.
        byte[] same = ArrayPool<byte>.Shared.Rent(width * height);
        double fuzz = FuzzyColor.Distance(image, image);
        RowParallel.For(height, image.Stride * (diagonal ? 12L : 6L), y =>
        {
            Span<byte> d = same.AsSpan(y * width, width);
            d.Clear();
            int n = image.Channels;
            ReadOnlySpan<float> row = image.Row(y);
            Equal(image, fuzz, row[n..], row, d[1..], 1);
            if (y == 0) return;
            ReadOnlySpan<float> above = image.Row(y - 1);
            Equal(image, fuzz, row, above, d, 2);
            if (!diagonal) return;
            Equal(image, fuzz, row[n..], above, d[1..], 4);
            Equal(image, fuzz, row, above[n..], d[..^1], 8);
        });
        for (int y = 0; y < height; y++)
        {
            int start = y * width;
            ReadOnlySpan<byte> s = same.AsSpan(start, width);
            for (int x = 0; x < s.Length; x++)
            {
                int o = start + x, b = s[x], root = o;
                parent[o] = o;
                if ((b & 1) != 0) root = parent[o] = Root(parent, o - 1);
                if ((b & 2) != 0) root = Join(parent, root, o - width);
                if ((b & 4) != 0) root = Join(parent, root, o - width - 1);
                if ((b & 8) != 0) root = Join(parent, root, o - width + 1);
                parent[o] = root;
            }
        }
        ArrayPool<byte>.Shared.Return(same);
    }

    private static int Root(int[] parent, int i)
    {
        while (parent[i] is int p && p != i)
        {
            parent[i] = parent[p];
            i = parent[i];
        }
        return i;
    }

    private static int Join(int[] parent, int root, int other)
    {
        if (parent[other] == root) return root;
        other = Root(parent, other);
        if (other == root) return root;
        (int low, int high) = other < root ? (other, root) : (root, other);
        return parent[high] = low;
    }

    /// <summary>Sets a bit where pixels of two runs match.</summary>
    private static void Equal(Image image, double fuzz, ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<byte> d, byte bit)
    {
        int n = image.Channels;
        for (int x = 0, i = 0; x < d.Length; x++, i += n)
        {
            ReadOnlySpan<float> p = a.Slice(i, n), q = b.Slice(i, n);
            if (p[0] == q[0] && p.SequenceEqual(q) || FuzzyColor.Matches(Color(image, p), Color(image, q), fuzz)) d[x] |= bit;
        }
    }

    private static PixelColor Color(Image image, ReadOnlySpan<float> p)
    {
        double red = p[0], green = image.ColorChannels > 1 ? p[1] : red, blue = image.ColorChannels > 1 ? p[2] : red;
        return new(red, green, blue, image.HasAlpha ? p[image.ColorChannels] : Quantum.Range, image.ColorChannels == 4 ? p[3] : 0.0,
            image.Colorspace, image.HasAlpha);
    }

    /// <summary>Numbers the areas in raster order and measures them.</summary>
    private static Span<Item> Collect(Image image, int[] labels, out int background)
    {
        int width = image.Width, n = image.Channels, count = 0, green = image.ColorChannels > 1 ? 1 : 0, blue = 2 * green;
        Item[] items = new Item[64];
        for (int y = 0, o = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> p = image.Row(y);
            for (int x = 0, i = 0; x < width; x++, i += n, o++)
            {
                int id = labels[o];
                if (id != o) id = labels[id];
                else
                {
                    if (count >= MaxObjects) throw new MagickException("-connected-components: too many objects");
                    if (count == items.Length) Array.Resize(ref items, 2 * count);
                    id = count++;
                    // The sum of alpha starts at opaque, as in the original.
                    items[id] = new() { Id = id, Left = x, Top = y, Right = x, Alpha = Quantum.Range };
                }
                labels[o] = id;
                ref Item item = ref items[id];
                item.Left = Math.Min(item.Left, x);
                item.Right = Math.Max(item.Right, x);
                item.Bottom = y;
                item.Red += Quantum.Scale * p[i];
                item.Green += Quantum.Scale * p[i + green];
                item.Blue += Quantum.Scale * p[i + blue];
                if (image.ColorChannels == 4) item.Black += Quantum.Scale * p[i + 3];
                if (image.HasAlpha) item.Alpha += Quantum.Scale * p[i + image.ColorChannels];
                item.Area++;
            }
        }
        background = 0;
        for (int i = 0; i < count; i++)
        {
            ref Item item = ref items[i];
            double weight = Quantum.Scale * item.Area;
            item.Red /= weight;
            item.Green /= weight;
            item.Blue /= weight;
            item.Black /= weight;
            if (image.HasAlpha) item.Alpha /= weight;
            if (item.Area > items[background].Area) background = i;
        }
        return items.AsSpan(0, count);
    }

    private static PixelColor Mean(Image image, in Item item)
        => new(item.Red, item.Green, item.Blue, item.Alpha, item.Black, image.Colorspace, image.HasAlpha);

    /// <summary>Applies the options that decide which objects to merge.</summary>
    private static void Select(Image image, int[] labels, Span<Item> items, int background0, List<(string, double[])> metrics)
    {
        int background = background0;
        double low = 0.0, high = Quantum.Epsilon;
        foreach (ref Item item in items) high += item.Area;
        if (Option(image, "background-id") is { } id) background = (int)Integer(id);
        if (Option(image, "area-threshold") is { } area)
        {
            Range(area, ref low, ref high);
            for (int i = 0; i < items.Length; i++)
                if ((items[i].Area < low || items[i].Area >= high) && i != background) items[i].Merge = true;
        }
        if (Option(image, "keep-colors") is { } keepColors)
        {
            foreach (ref Item item in items) item.Merge = true;
            MarkColors(image, items, keepColors, merge: false);
        }
        if ((Option(image, "keep-ids") ?? Option(image, "keep")) is { } keep)
        {
            foreach (ref Item item in items) item.Merge = true;
            MarkIds(items, keep, merge: false);
        }
        if (Option(image, "keep-top") is { } top)
        {
            int count = (int)Math.Clamp(Integer(top), 0, items.Length - 1);
            int[] order = [.. Enumerable.Range(0, items.Length)];
            double[] areas = new double[items.Length];
            for (int i = 0; i < areas.Length; i++) areas[i] = items[i].Area;
            order = [.. order.OrderByDescending(i => areas[i])];
            foreach (int i in order.AsSpan(count + 1)) items[i].Merge = true;
        }
        if (Option(image, "remove-colors") is { } removeColors) MarkColors(image, items, removeColors, merge: true);
        if ((Option(image, "remove-ids") ?? Option(image, "remove")) is { } remove) MarkIds(items, remove, merge: true);
        foreach (Metric metric in Enum.GetValues<Metric>())
        {
            string name = metric switch { Metric.MajorAxis => "major-axis", Metric.MinorAxis => "minor-axis", _ => metric.ToString().ToLowerInvariant() };
            if (Option(image, name + "-threshold") is not { } threshold) continue;
            Range(threshold, ref low, ref high);
            double[] values = Measure(image, metric, labels, items);
            metrics.Add((name, values));
            for (int i = 0; i < items.Length; i++)
                if ((values[i] < low || values[i] >= high) && i != background) items[i].Merge = true;
        }
        // The background is never merged.
        if ((uint)background < (uint)items.Length) items[background].Merge = false;
    }

    /// <summary>strtol() and what follows from it: leading blanks and sign, 0 without digits.</summary>
    private static long Integer(string text)
    {
        int p = 0;
        return Integer(text, ref p);
    }

    private static long Integer(string s, ref int p)
    {
        int i = p;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        bool negative = i < s.Length && s[i] == '-';
        if (i < s.Length && s[i] is '-' or '+') i++;
        int start = i;
        long v = 0;
        for (; i < s.Length && char.IsAsciiDigit(s[i]); i++) v = Math.Min(v * 10 + (s[i] - '0'), int.MaxValue);
        if (i > start) p = i;
        return negative ? -v : v;
    }

    /// <summary>sscanf "%lf%*[ -]%lf": values that are missing stay as they are.</summary>
    private static void Range(string text, ref double low, ref double high)
    {
        int p = 0;
        if (!Number(text, ref p, ref low)) return;
        int start = p;
        while (p < text.Length && text[p] is ' ' or '-') p++;
        if (p == start) return;
        Number(text, ref p, ref high);

        static bool Number(string text, ref int p, ref double value)
        {
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            int length = 0;
            double v = Geometry.ReadDouble(text.AsSpan(p), ref length);
            if (length == 0) return false;
            value = v;
            p += length;
            return true;
        }
    }

    private static void MarkColors(Image image, Span<Item> items, string list, bool merge)
    {
        foreach (string name in list.Split(';'))
        {
            if (!ColorParser.TryParse(name, out PixelColor color))
            {
                // The original goes on with the colour it started from.
                Session.Notify($"unrecognized color `{name}'");
                color = new(0, 0, 0);
            }
            double fuzz = image.Attributes.Fuzz * image.Attributes.Fuzz;
            foreach (ref Item item in items) if (FuzzyColor.Matches(Mean(image, item), color, fuzz)) item.Merge = merge;
        }
    }

    /// <summary>Ids and ranges of them, "1,3-5"; negative ones count from the end.</summary>
    private static void MarkIds(Span<Item> items, string s, bool merge)
    {
        for (int p = 0; p < s.Length;)
        {
            while (p < s.Length && (char.IsWhiteSpace(s[p]) || s[p] == ',')) p++;
            int start = p;
            long first = Integer(s, ref p);
            if (p == start) break;
            if (first < 0) first += items.Length;
            long last = first;
            while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
            if (p < s.Length && s[p] == '-')
            {
                p++;
                last = Integer(s, ref p);
                if (last < 0) last += items.Length;
            }
            (first, last) = (Math.Max(Math.Min(first, last), 0), Math.Min(Math.Max(first, last), items.Length - 1));
            for (long i = first; i <= last; i++) items[(int)i].Merge = merge;
        }
    }

    /// <summary>Values for the objects not yet marked for merging; 0 for the others.</summary>
    private static double[] Measure(Image image, Metric metric, int[] labels, Span<Item> items)
    {
        int width = image.Width, height = image.Height;
        double[] values = new double[items.Length];
        if (metric == Metric.Diameter)
        {
            for (int i = 0; i < items.Length; i++) values[i] = Math.Ceiling(Math.Sqrt(4.0 * items[i].Area / Math.PI) - 0.5);
            return values;
        }
        if (metric is Metric.Perimeter or Metric.Circularity)
        {
            (int Diagonal, int One, int Two, int Three)[] patterns = Patterns(image, labels, items);
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Merge) continue;
                (int diagonal, int one, int two, int three) = patterns[i];
                double perimeter = Math.Ceiling(HalfRoot2 * one + 1.0 * two + HalfRoot2 * three + Math.Sqrt(2.0) * diagonal - 0.5);
                values[i] = metric == Metric.Perimeter ? perimeter
                    : 4.0 * Math.PI * items[i].Area * Quantum.SafeReciprocal(perimeter * perimeter);
            }
            return values;
        }
        (double XX, double YY, double XY)[] moments = Moments(labels, items, width, height);
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i].Merge) continue;
            (double m20, double m02, double m11) = moments[i];
            double scale = 2.0 * Quantum.SafeReciprocal(items[i].Area), d = Math.Sqrt(4.0 * m11 * m11 + (m20 - m02) * (m20 - m02));
            double major = Math.Sqrt(scale * (m20 + m02 + d)), minor = Math.Sqrt(scale * Math.Max(0.0, m20 + m02 - d));
            switch (metric)
            {
                case Metric.MajorAxis: values[i] = major; break;
                case Metric.MinorAxis: values[i] = minor; break;
                case Metric.Eccentricity:
                    values[i] = Math.Sqrt(Math.Max(0.0, 1.0 - minor * minor * Quantum.SafeReciprocal(major * major)));
                    break;
                default:
                    double angle = 180.0 * (0.5 * Math.Atan2(2.0 * m11, m20 - m02)) / Math.PI;
                    values[i] = angle < 0.0 ? angle + 180.0 : angle;
                    break;
            }
        }
        return values;
    }

    private const double HalfRoot2 = 0.70710678118654752440;

    /// <summary>
    /// Counts, per object, the 2 by 2 windows by how many of their pixels belong to it. Labels beyond the edges are those of
    /// the virtual pixels of <paramref name="image"/>.
    /// </summary>
    private static (int, int, int, int)[] Patterns(Image image, int[] labels, ReadOnlySpan<Item> items)
    {
        int count = items.Length, width = image.Width, height = image.Height;
        var patterns = new (int Diagonal, int One, int Two, int Three)[count];
        // The rows above and below the corners of the windows, with a column at either side.
        int[] upper = new int[width + 2], lower = new int[width + 2];
        Span<int> w = stackalloc int[4];
        Labels(image, labels, -1, lower);
        for (int y = -1; y < height; y++)
        {
            (upper, lower) = (lower, upper);
            Labels(image, labels, y + 1, lower);
            for (int x = 0; x <= width; x++)
            {
                (w[0], w[1], w[2], w[3]) = (upper[x], upper[x + 1], lower[x], lower[x + 1]);
                if (w[0] == w[1] && w[0] == w[2] && w[0] == w[3]) continue;
                for (int k = 0; k < 4; k++)
                {
                    int label = w[k], n = 1;
                    if ((uint)label >= (uint)count || w[..k].Contains(label)) continue;
                    // Each object is searched within its bounds and one pixel around, so not where it reappears beyond an edge.
                    ref readonly Item item = ref items[label];
                    if (x < item.Left || x > item.Right + 1 || y < item.Top - 1 || y > item.Bottom) continue;
                    for (int j = k + 1; j < 4; j++) if (w[j] == label) n++;
                    ref (int Diagonal, int One, int Two, int Three) p = ref patterns[label];
                    if (n == 1) p.One++;
                    else if (n == 3) p.Three++;
                    else if (k == 0 && w[3] == label || k == 1 && w[2] == label) p.Diagonal++;
                    else p.Two++;
                }
            }
        }
        return patterns;
    }

    /// <summary>
    /// The labels of a row, from column -1 to the width. The index of a constant virtual pixel is 0, which is the first object,
    /// unless there are so many channels that the loop over them reaches the index and sets it to the constant.
    /// </summary>
    private static void Labels(Image image, int[] labels, int y, Span<int> row)
    {
        int constant = image.Channels <= 4 ? 0 : image.Attributes.VirtualPixel switch
        {
            VirtualPixelMethod.Gray => (int)(Quantum.Range / 2),
            VirtualPixelMethod.White or VirtualPixelMethod.Mask => (int)Quantum.Range,
            _ => 0,
        };
        bool inside = (uint)y < (uint)image.Height;
        if (inside) labels.AsSpan(y * image.Width, image.Width).CopyTo(row[1..]);
        for (int x = -1; x < row.Length - 1; x += inside && x < 0 ? image.Width + 1 : 1)
        {
            int u = x, v = y;
            row[x + 1] = VirtualPixels.TryResolve(image, ref u, ref v) ? labels[v * image.Width + u] : constant;
        }
    }

    private static (double, double, double)[] Moments(int[] labels, Span<Item> items, int width, int height)
    {
        var moments = new (double XX, double YY, double XY)[items.Length];
        foreach (ref Item item in items) item.X = item.Y = 0.0;
        for (int y = 0, o = 0; y < height; y++)
            for (int x = 0; x < width; x++, o++)
            {
                ref Item item = ref items[labels[o]];
                item.X += x - item.Left;
                item.Y += y - item.Top;
            }
        foreach (ref Item item in items)
        {
            item.X *= Quantum.SafeReciprocal(item.Area);
            item.Y *= Quantum.SafeReciprocal(item.Area);
        }
        for (int y = 0, o = 0; y < height; y++)
            for (int x = 0; x < width; x++, o++)
            {
                ref Item item = ref items[labels[o]];
                double dx = x - item.Left - item.X, dy = y - item.Top - item.Y;
                ref (double XX, double YY, double XY) m = ref moments[labels[o]];
                m.XY = Math.FusedMultiplyAdd(dx, dy, m.XY);
                m.XX = Math.FusedMultiplyAdd(dx, dx, m.XX);
                m.YY = Math.FusedMultiplyAdd(dy, dy, m.YY);
            }
        return moments;
    }

    /// <summary>
    /// Gives the pixels of each marked object, within its original bounds, to the neighbour it touches most. Only neighbours
    /// before a pixel count, and rows and columns wrap around; without any the first object gets them.
    /// </summary>
    private static void Merge(int[] labels, Span<Item> items, int background, int width, int height, bool diagonal)
    {
        List<int> neighbours = [];
        for (int i = 0; i < items.Length; i++)
        {
            if (!items[i].Merge) continue;
            ref Item item = ref items[i];
            neighbours.Clear();
            for (int y = item.Top; y <= item.Bottom; y++)
            {
                int row = y * width, above = (y == 0 ? height - 1 : y - 1) * width;
                for (int x = item.Left; x <= item.Right; x++)
                {
                    if (labels[row + x] != i) continue;
                    int left = x == 0 ? width - 1 : x - 1;
                    if (diagonal) Count(items, neighbours, labels[above + left], i);
                    Count(items, neighbours, labels[above + x], i);
                    if (diagonal) Count(items, neighbours, labels[above + (x == width - 1 ? 0 : x + 1)], i);
                    Count(items, neighbours, labels[row + left], i);
                }
            }
            int id = 0;
            foreach (int j in neighbours)
                if (items[j].Census > items[id].Census || items[j].Census == items[id].Census && j < id) id = j;
            foreach (int j in neighbours) items[j].Census = 0;
            item.Area = 0.0;
            for (int y = item.Top; y <= item.Bottom; y++)
                labels.AsSpan(y * width + item.Left, item.Width).Replace(i, id);
        }

        static void Count(Span<Item> items, List<int> neighbours, int j, int i)
        {
            if (j == i) return;
            if (items[j].Census++ == 0) neighbours.Add(j);
        }
    }

    private static List<ConnectedObject> Report(Image image, int[] labels, Span<Item> items, List<(string Name, double[] Values)> metrics)
    {
        int width = image.Width;
        bool[] listed = new bool[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            ref Item item = ref items[i];
            listed[i] = item.Area != 0.0;
            (item.Left, item.Top, item.Right, item.Bottom, item.Area, item.X, item.Y) = (width, image.Height, 0, 0, 0.0, 0.0, 0.0);
        }
        for (int y = 0, o = 0; y < image.Height; y++)
            for (int x = 0; x < width; x++, o++)
            {
                ref Item item = ref items[labels[o]];
                item.Left = Math.Min(item.Left, x);
                item.Right = Math.Max(item.Right, x);
                item.Top = Math.Min(item.Top, y);
                item.Bottom = y;
                item.X += x;
                item.Y += y;
                item.Area++;
            }
        List<ConnectedObject> all = [];
        for (int i = 0; i < items.Length; i++)
        {
            ref Item item = ref items[i];
            if (!listed[i]) continue;
            double area = Math.Max(item.Area, 1.0);
            all.Add(new(i, new(item.Left, item.Top, item.Width, item.Height), item.X / area, item.Y / area, item.Area, Mean(image, item),
                [.. metrics.Select(m => (m.Name, m.Values[i]))]));
        }
        string? order = Option(image, "sort");
        bool descending = string.Equals(Option(image, "sort-order"), "decreasing", StringComparison.OrdinalIgnoreCase);
        Func<ConnectedObject, double>? key = order?.ToLowerInvariant() switch
        {
            "area" => static o => o.Area,
            "width" => static o => o.Bounds.Width,
            "height" => static o => o.Bounds.Height,
            "x" => static o => o.Bounds.X,
            "y" => static o => o.Bounds.Y,
            _ => null,
        };
        // Stable, like glibc's qsort().
        return key is null ? [.. all.OrderByDescending(static o => o.Area)] : descending ? [.. all.OrderByDescending(key)] : [.. all.OrderBy(key)];
    }

    /// <summary>Labels as gray values 0..65535, or the colours of the objects.</summary>
    private static void Paint(Image image, int[] labels, Span<Item> items, bool mean)
    {
        int n = image.Channels, width = image.Width;
        float[] colors = new float[items.Length * n];
        PixelColor[] map = new PixelColor[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            Span<float> c = colors.AsSpan(i * n, n);
            PixelColor p = map[i] = mean ? Mean(image, items[i]) : new(i, i, i, Colorspace: image.Colorspace, HasAlpha: image.HasAlpha);
            c[0] = Quantum.FromDouble(image.ColorChannels == 1 ? p.Blue : p.Red);
            if (image.ColorChannels > 1) (c[1], c[2]) = (Quantum.FromDouble(p.Green), Quantum.FromDouble(p.Blue));
            if (image.ColorChannels == 4) c[3] = Quantum.FromDouble(p.Black);
            if (image.HasAlpha) c[image.ColorChannels] = mean ? Quantum.FromDouble(p.Alpha) : Quantum.Opaque;
        }
        _ = image.MutablePixels;
        (image.Attributes.Depth, image.Attributes.StorageClass, image.Attributes.Colormap) = (16, StorageClass.Pseudo, map);
        RowParallel.For(image.Height, image.Stride * 2L, y =>
        {
            ReadOnlySpan<int> s = labels.AsSpan(y * width, width);
            Span<float> d = image.MutableRow(y);
            if (n == 1) for (int x = 0; x < s.Length && x < d.Length; x++) d[x] = colors[s[x]];
            else for (int x = 0, o = 0; x < s.Length; x++, o += n) colors.AsSpan(s[x] * n, n).CopyTo(d.Slice(o, n));
        });
    }
}
