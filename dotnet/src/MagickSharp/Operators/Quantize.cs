using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using P = System.Runtime.Intrinsics.Vector256<double>;
using S = System.Runtime.Intrinsics.Vector128<float>;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    /// <summary>The colour count of the last -colors; +remap reuses it, as QuantizeInfo does in the original.</summary>
    private const string LastColors = "quantize:colors";

    /// <summary>Whether the last -colors came with -verbose.</summary>
    private const string LastMeasure = "quantize:measure";

    static partial void RegisterQuantize(OperatorTable table)
    {
        table.List("-colors", 1, static (context, args) =>
        {
            int colors = (int)Math.Clamp(OptionParser.Number(args[0]), 0, int.MaxValue);
            if (colors == 0) throw new MagickException($"invalid argument for option '-colors': {args[0]}");
            context.Settings.Options[LastColors] = colors.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // The original's QuantizeInfo keeps this for a later -remap, too.
            if (args.Settings.IsVerbose) context.Settings.Options[LastMeasure] = "true";
            else context.Settings.Options.Remove(LastMeasure);
            QuantizeSettings settings = GetQuantizeSettings(args.Settings) with { Colors = colors };
            foreach (Image image in context.Images)
            {
                if (Quantization.HasColormap(image) && image.Attributes.Colormap!.Length <= colors) Quantization.CompressColormap(image);
                else Quantization.Quantize(image, settings);
            }
        });
        table.Each("-posterize", 1, static (image, args) =>
        {
            GeometryInfo g = Parse(args[0], out _);
            Quantization.Posterize(image, (int)g.Rho, GetQuantizeSettings(args.Settings).Dither);
        });
        table.List("+remap", 0, static (context, args) => Quantization.Quantize(context.Images, GetQuantizeSettings(args.Settings)));
        table.List("-remap", 1, static (context, args) =>
        {
            List<Image> maps = Coders.ImageFile.ReadFile(args[0], args.Settings);
            context.Settings.Session.SetValue("cache:" + args[0], maps[0].Attributes.FileName);
            foreach (Image image in context.Images) Quantization.Remap(image, maps[0], GetQuantizeSettings(args.Settings));
            foreach (Image map in maps) map.Dispose();
        });
        table.Each("-kmeans", 1, static (image, args) =>
        {
            GeometryInfo g = Parse(args[0], out GeometryFlags flags);
            Quantization.Kmeans(image, (int)g.Rho, (flags & GeometryFlags.Sigma) != 0 ? (int)g.Sigma : 300,
                (flags & GeometryFlags.Xi) != 0 ? g.Xi : 0.0001);
        });
        table.Each("-unique-colors", 0, static (image, _) => Quantization.UniqueColors(image));
    }

    internal static QuantizeSettings GetQuantizeSettings(MagickSettings settings) => new(
        settings.Option(LastColors) is { } colors ? OptionParser.Integer(colors) : 256,
        settings.Option("treedepth") is { } depth ? OptionParser.Integer(depth) : 0,
        settings.Dither switch
        {
            null => DitherMethod.Riemersma,
            "" => DitherMethod.None,
            string name => OptionParser.Enum<DitherMethod>(name),
        },
        settings.Option("quantize") is { } space ? OptionParser.Enum<Colorspace>(space) : Colorspace.Undefined,
        settings.Option(LastMeasure) is not null);
}

/// <summary>-colors, -posterize, -remap, -kmeans and -unique-colors (quantize.c).</summary>
public static class Quantization
{
    /// <summary>QuantizeImage(): reduces the image to at most <see cref="QuantizeSettings.Colors"/> colours.</summary>
    public static void Quantize(Image image, in QuantizeSettings settings)
    {
        int maximum = ColorLimit(settings);
        bool gray = ImageTypes.IdentifyGray(image) != ImageType.Undefined;
        if (gray)
        {
            // SetGrayscaleImage(). An image known to be gray stays in the colorspace it has.
            if (image.Attributes.Type != ImageType.Grayscale) ColorspaceTransform.Convert(image, Colorspace.Gray);
            // Two passes that set indexes, the first unless there are some.
            if (image.IsMasked && !ImageTypes.IsIndexed(image)) image.Rewrite();
            image.Rewrite();
            image.Attributes.StorageClass = StorageClass.Pseudo;
            image.Attributes.Type = ImageType.Grayscale;
            ImageTypes.TrySetMonochrome(image);
        }
        int depth = settings.TreeDepth;
        if (depth == 0)
        {
            depth = 1;
            for (int colors = maximum; colors != 0; colors >>= 2) depth++;
            if (settings.Dither != DitherMethod.None && depth > 2) depth--;
            if (image.HasAlpha && depth > 5) depth--;
            if (gray) depth = ColorOctree.MaxDepth;
        }
        using ColorOctree tree = new(settings, depth, maximum);
        tree.Classify(image);
        tree.Reduce();
        Assign(image, tree);
    }

    /// <summary>QuantizeImages(): reduces a sequence to one common set of colours.</summary>
    public static void Quantize(IReadOnlyList<Image> images, in QuantizeSettings settings)
    {
        if (images.Count == 1)
        {
            Quantize(images[0], settings);
            return;
        }
        int maximum = ColorLimit(settings), depth = settings.TreeDepth;
        if (depth == 0)
        {
            depth = 1;
            for (int colors = maximum; colors != 0; colors >>= 2) depth++;
            if (settings.Dither != DitherMethod.None) depth--;
        }
        using ColorOctree tree = new(settings, depth, maximum) { SequenceAlpha = images.Any(static i => i.HasAlpha) };
        foreach (Image image in images) tree.Classify(image);
        tree.Reduce();
        foreach (Image image in images) Assign(image, tree);
    }

    private static int ColorLimit(in QuantizeSettings settings)
        => settings.Colors is <= 0 or > ColorOctree.MaxColormap ? ColorOctree.MaxColormap : settings.Colors;

    /// <summary>RemapImage(): replaces every pixel by the closest colour of <paramref name="map"/>.</summary>
    public static void Remap(Image image, Image map, in QuantizeSettings settings)
    {
        using ColorOctree tree = new(settings with { Colorspace = map.Colorspace }, ColorOctree.MaxDepth, ColorOctree.MaxColormap);
        tree.Classify(map);
        tree.Settings = tree.Settings with { Colors = tree.Colors };
        tree.Reduce();
        Assign(image, tree);
    }

    /// <summary>Whether the image still holds only colours of its colormap.</summary>
    internal static bool HasColormap(Image image)
    {
        ImageAttributes a = image.Attributes;
        if (a.StorageClass != StorageClass.Pseudo || a.Colormap is not { Length: > 0 } map) return false;
        if (map.Length <= 256) return Coders.IndexedImage.Recognize(image, map);
        HashSet<S> colors = new(map.Length);
        foreach (PixelColor c in map)
            colors.Add(Key(image, c));
        S[] pixels = ArrayPool<S>.Shared.Rent(image.Width);
        bool match = true;
        for (int y = 0; match && y < image.Height; y++)
        {
            LoadKeys(image, y, pixels);
            for (int x = 0; match && x < image.Width; x++)
                if (x == 0 || pixels[x] != pixels[x - 1]) match = colors.Contains(pixels[x]);
        }
        ArrayPool<S>.Shared.Return(pixels);
        return match;
    }

    /// <summary>An entry of the colormap as it is stored in the image.</summary>
    internal static S Key(Image image, PixelColor c)
    {
        float alpha = image.HasAlpha && !image.Attributes.ColormapAlphaIsStale ? (float)c.Alpha : Quantum.Opaque, blue = (float)c.Blue;
        return image.ColorChannels == 1 ? Vector128.Create(blue).WithElement(3, alpha) : Vector128.Create((float)c.Red, (float)c.Green, blue, alpha);
    }

    /// <summary>The pixels of a row in a form that compares with <see cref="Key"/>.</summary>
    internal static void LoadKeys(Image image, int y, Span<S> pixels)
    {
        ColorOctree.LoadRow(image, y, pixels);
        if (!image.Attributes.ColormapAlphaIsStale) return;
        foreach (ref S p in pixels[..image.Width]) p = p.WithElement(3, Quantum.Opaque);
    }

    /// <summary>Runs an operator that maps colours to colours, and gives the entries of the colormaps the new values, too.</summary>
    internal static void WithColormap(PipelineContext context, OperatorArguments args, Action<PipelineContext, OperatorArguments> run)
    {
        // NegateImage() forgets the alpha values of the colormap.
        bool keepsAlpha = args.Name.EndsWith("negate", StringComparison.OrdinalIgnoreCase);
        Image?[] before = [.. context.Images.Select(static i => HasColormap(i) ? i.Clone() : null)];
        Image[] images = [.. context.Images];
        run(context, args);
        for (int i = 0; i < images.Length; i++)
        {
            using Image? old = before[i];
            Image image = images[i];
            if (old is null || (image.Width, image.Height) != (old.Width, old.Height)) continue;
            PixelColor[] map = old.Attributes.Colormap!;
            Dictionary<S, S> changed = [];
            S[] from = ArrayPool<S>.Shared.Rent(image.Width), to = ArrayPool<S>.Shared.Rent(image.Width);
            for (int y = 0; y < image.Height; y++)
            {
                Cancellation.Check();
                LoadKeys(old, y, from);
                ColorOctree.LoadRow(image, y, to);
                for (int x = 0; x < image.Width; x++) if (x == 0 || from[x] != from[x - 1]) changed.TryAdd(from[x], to[x]);
            }
            ArrayPool<S>.Shared.Return(from);
            ArrayPool<S>.Shared.Return(to);
            PixelColor[] next = new PixelColor[map.Length];
            PixelColor[] unused = [.. map.Where(c => !changed.ContainsKey(Key(old, c)))];
            if (unused.Length > 0)
            {
                // An entry that no pixel has: this takes the value that a pixel would get.
                Image strip = old.CloneEmpty(unused.Length, 1);
                Span<float> row = strip.MutableRow(0);
                for (int x = 0; x < unused.Length; x++) Store(row, x, strip.Channels, Key(old, unused[x]));
                strip.Attributes.StorageClass = StorageClass.Direct;
                PipelineContext side = new() { Images = [strip], Settings = context.Settings };
                run(side, args);
                S[] values = new S[unused.Length];
                ColorOctree.LoadRow(side.Images[0], 0, values);
                for (int x = 0; x < unused.Length; x++) changed.TryAdd(Key(old, unused[x]), values[x]);
                side.Images[0].Dispose();
            }
            for (int k = 0; k < map.Length; k++)
            {
                S c = changed[Key(old, map[k])];
                next[k] = map[k] with { Red = c[0], Green = c[1], Blue = c[2], Alpha = image.HasAlpha && !keepsAlpha ? c[3] : map[k].Alpha };
            }
            image.Attributes.Colormap = next;
            image.Attributes.ColormapAlphaIsStale = old.Attributes.ColormapAlphaIsStale || keepsAlpha && image.HasAlpha;
            image.Attributes.StorageClass = StorageClass.Pseudo;
        }
    }

    /// <summary>CompressImageColormap(): drops unused and duplicate colours without dithering.</summary>
    public static void CompressColormap(Image image)
        => Quantize(image, new(image.Attributes.Colormap!.Length, ColorOctree.MaxDepth, DitherMethod.None));

    // ---- assignment

    /// <summary>AssignImageColors(): replaces the pixels by colours of the tree, dithering if asked to.</summary>
    private static void Assign(Image image, ColorOctree tree)
    {
        QuantizeSettings settings = tree.Settings;
        Colorspace original = image.Colorspace;
        if (settings.Colorspace != Colorspace.Undefined) ColorspaceTransform.Convert(image, settings.Colorspace);
        tree.DefineColormap();
        S[] output = OutputColors(tree);
        using Image? before = settings.MeasureError ? image.Clone() : null;
        if (settings.Dither != DitherMethod.None) tree.PrepareCache();
        bool back = settings.Colorspace != Colorspace.Undefined && !AlphaChannel.IsSrgbCompatible(original);
        byte[]? indices = null;
        if (image.IsMasked) AssignUnderMask(image, tree, output);
        else
        {
            if (output.Length <= 256) indices = IndexPlane.Rent(image.Width * image.Height);
            AssignPixels(image, tree, output, indices);
        }
        SetColormap(image, output);
        if (indices is not null) image.AttachIndexes(indices, image.Attributes.Colormap!);
        if (before is not null) MeasureError(image, before);
        if (back)
            ColorspaceTransform.Convert(image, original);
    }

    private static void AssignPixels(Image image, ColorOctree tree, S[] output, byte[]? indices = null)
    {
        _ = image.MutablePixels;
        if (tree.Settings.Dither == DitherMethod.None)
        {
            AssignClosest(image, tree, output, indices);
            return;
        }
        double diffusion = image.Attributes.Artifacts.TryGetValue("dither:diffusion-amount", out string? amount)
            ? OptionParser.NumberOrPercent(amount, 1.0) : 1.0;
        if (tree.Settings.Dither == DitherMethod.Riemersma) new RiemersmaDither(image, tree, output, diffusion, indices).Run();
        else FloydSteinberg(image, tree, output, diffusion, indices);
    }

    /// <summary>
    /// The original writes twice: with the indexes the plain colours, and then everything the colormap says (SyncImage()).
    /// A mask blends both times.
    /// </summary>
    private static void AssignUnderMask(Image image, ColorOctree tree, S[] output)
    {
        Image last = image.Clone();
        last.DropMasks();
        if (tree.Settings.MeasureError) image.Rewrite();
        else
        {
            using Image first = last.Clone();
            AssignPixels(first, tree, tree.Colormap.AsSpan(0, tree.ColormapLength).ToArray());
            // Alpha only if it took part, and never black.
            ReadOnlySpan<float> s = first.Pixels;
            Span<float> d = image.MutablePixels;
            for (int i = 0; i < d.Length; i++)
                if (i % image.Channels is int c && (c < Math.Min(image.ColorChannels, 3) || c == image.AlphaIndex && tree.AssociateAlpha)) d[i] = s[i];
            image.Synchronize();
        }
        AssignPixels(last, tree, output);
        image.Overwrite(last);
        // A change of colorspace begins by writing the colours of the colormap once more.
        image.KeepIndexed(last);
    }

    /// <summary>GetImageQuantizeError(): how far the image is from what it was.</summary>
    private static void MeasureError(Image image, Image before)
    {
        ImageAttributes a = image.Attributes;
        a.TotalColors = ColorHistogram.Count(before);
        double sum = 0, squares = 0, maximum = 0;
        S[] from = ArrayPool<S>.Shared.Rent(image.Width), to = ArrayPool<S>.Shared.Rent(image.Width);
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            ColorOctree.LoadRow(before, y, from);
            ColorOctree.LoadRow(image, y, to);
            for (int x = 0; x < image.Width; x++)
            {
                double alpha = image.HasAlpha ? Quantum.Scale * from[x][3] : 1.0, beta = image.HasAlpha ? Quantum.Scale * to[x][3] : 1.0;
                for (int c = 0; c < 3; c++)
                {
                    double distance = Math.Abs(alpha * from[x][c] - beta * to[x][c]);
                    sum += distance;
                    squares += distance * distance;
                    maximum = Math.Max(maximum, distance);
                }
            }
        }
        ArrayPool<S>.Shared.Return(from);
        ArrayPool<S>.Shared.Return(to);
        double area = 3.0 * image.Width * image.Height;
        a.QuantizeError = (sum / area, (double)Quantum.Scale * Quantum.Scale * squares / area, Quantum.Scale * maximum);
    }

    /// <summary>The colours to write. Two-colour quantization in gray gives pure black and white.</summary>
    private static S[] OutputColors(ColorOctree tree)
    {
        S[] colors = tree.Colormap.AsSpan(0, tree.ColormapLength).ToArray();
        if (tree.Settings.Colors != 2 || tree.Settings.Colorspace is not (Colorspace.Gray or Colorspace.LinearGray) || colors.Length == 0) return colors;
        double first = Luma(colors[0]), level = first < Quantum.Range / 2.0 ? 0.0 : Quantum.Range;
        if (colors.Length > 1) level = first > Luma(colors[1]) ? Quantum.Range : 0.0;
        colors[0] = Vector128.Create((float)level).WithElement(3, colors[0][3]);
        if (colors.Length > 1) colors[1] = Vector128.Create((float)(Quantum.Range - level)).WithElement(3, colors[1][3]);
        return colors;
    }

    private static double Luma(S c) => 0.212656 * c[0] + 0.715158 * c[1] + 0.072186 * c[2];

    private static void SetColormap(Image image, ReadOnlySpan<S> colors)
    {
        PixelColor[] map = new PixelColor[colors.Length];
        for (int i = 0; i < map.Length; i++)
            map[i] = new(colors[i][0], colors[i][1], colors[i][2], colors[i][3], 0, image.Colorspace, image.HasAlpha);
        image.Attributes.Colormap = map;
        image.Attributes.StorageClass = StorageClass.Pseudo;
    }

    /// <summary>Writes (r, g, b, alpha) to a pixel. The colormap knows no black, so K becomes 0 as in the original.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<float> row, int x, int channels, S color)
    {
        int i = x * channels;
        switch (channels)
        {
            case 3:
            {
                Span<float> p = row.Slice(i, 3);
                p[0] = color.ToScalar();
                p[1] = color.GetElement(1);
                p[2] = color.GetElement(2);
                break;
            }
            case 4: color.CopyTo(row.Slice(i, 4)); break;
            case 1: row[i] = color.GetElement(2); break;
            case 2:
                row[i + 1] = color.GetElement(3);
                row[i] = color.GetElement(2);
                break;
            default:
                row[i + 4] = color.GetElement(3);
                color.WithElement(3, 0f).CopyTo(row.Slice(i, 4));
                break;
        }
    }

    /// <summary>For CMYK the fourth sample is K, which reads as opaque and is written as 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static S LoadPixel(ReadOnlySpan<float> row, int x, int channels, bool cmyk)
        => !cmyk ? ColorOctree.Load(row, x, channels)
            : Vector128.Create<float>(row.Slice(x * channels, 4)).WithElement(3, channels == 5 ? row[x * 5 + 4] : Quantum.Opaque);

    private static S[] ForStorage(Image image, S[] colors)
    {
        if (image.Channels == 4 && image.ColorChannels == 4)
            for (int i = 0; i < colors.Length; i++) colors[i] = colors[i].WithElement(3, 0f);
        return colors;
    }

    private static void AssignClosest(Image image, ColorOctree tree, S[] output, byte[]? indices)
    {
        S[] colors = ForStorage(image, output.AsSpan().ToArray());
        RowParallel.ForRange(image.Height, (long)image.Stride * 16, (from, to) =>
        {
            int width = image.Width, n = image.Channels;
            S[] rented = ArrayPool<S>.Shared.Rent(width);
            Span<S> pixels = rented.AsSpan(0, width);
            for (int y = from; y < to; y++)
            {
                ColorOctree.LoadRow(image, y, pixels);
                Span<float> row = image.MutableRow(y);
                int count;
                for (int x = 0; x < width; x += count)
                {
                    count = ColorOctree.RunLength(image, y, pixels, x);
                    int index = tree.FindClosest(ColorOctree.Clamp(ColorOctree.Associate(pixels[x], tree.AssociateAlpha)));
                    S color = colors[index];
                    for (int i = 0; i < count; i++) Store(row, x + i, n, color);
                    indices?.AsSpan(y * width + x, count).Fill((byte)index);
                }
            }
            ArrayPool<S>.Shared.Return(rented);
        });
    }

    private static P ErrorMask(ColorOctree tree) => tree.AssociateAlpha ? P.AllBitsSet : P.AllBitsSet.WithElement(3, 0.0);

    private static void FloydSteinberg(Image image, ColorOctree tree, S[] output, double diffusion, byte[]? indices)
    {
        int width = image.Width, n = image.Channels;
        bool associate = tree.AssociateAlpha, cmyk = image.ColorChannels == 4;
        S[] colors = ForStorage(image, output.AsSpan().ToArray());
        P mask = ErrorMask(tree), sixteenth = Vector256.Create(1.0 / 16.0);
        P seven = Vector256.Create(7.0 * diffusion), one = Vector256.Create(diffusion), five = Vector256.Create(5.0 * diffusion),
            three = Vector256.Create(3.0 * diffusion);
        // Two rows of errors with a zero border, so that no neighbour needs a test.
        P[] errors = ArrayPool<P>.Shared.Rent(2 * (width + 2));
        errors.AsSpan().Clear();
        for (int y = 0; y < image.Height; y++)
        {
            Cancellation.Check();
            Span<float> row = image.MutableRow(y);
            bool reverse = (y & 1) != 0;
            Span<P> current = errors.AsSpan(reverse ? width + 2 : 0, width + 2), previous = errors.AsSpan(reverse ? 0 : width + 2, width + 2);
            int step = reverse ? -1 : 1, u = reverse ? width - 1 : 0;
            P last = P.Zero;
            P behind = P.Zero, above = previous[u + 1];
            for (int x = 0; x < width; x++, u += step)
            {
                P ahead = previous[u + 1 + step];
                P pixel = ColorOctree.Associate(LoadPixel(row, u, n, cmyk), associate);
                pixel += seven * last * sixteenth;
                pixel += one * ahead * sixteenth;
                pixel += five * above * sixteenth;
                pixel += three * behind * sixteenth;
                S narrowed = ColorOctree.Narrow(ColorOctree.Clamp(pixel));
                pixel = ColorOctree.Widen(narrowed);
                int index = tree.FindCached(pixel, narrowed);
                Store(row, u, n, colors[index]);
                if (indices is not null) indices[y * width + u] = (byte)index;
                last = (pixel - tree.AssociatedColor(index)) & mask;
                current[u + 1] = last;
                behind = above;
                above = ahead;
            }
        }
        ArrayPool<P>.Shared.Return(errors);
    }

    /// <summary>Dithers along a Hilbert curve; the last 16 errors influence a pixel with exponentially falling weight.</summary>
    private sealed class RiemersmaDither
    {
        private const int Queue = 16;
        private enum Direction { None, North, West, East, South }

        private readonly Image _image;
        private readonly byte[]? _indices;
        private readonly ColorOctree _tree;
        private readonly S[] _colors;
        private readonly P[] _weights = new P[Queue];
        /// <summary>Every error is stored twice, 16 apart, so the queue is always one contiguous slice.</summary>
        private readonly P[] _errors = new P[2 * Queue];
        private readonly P _mask;
        private readonly int _width, _height, _channels;
        private readonly bool _cmyk;
        private int _head, _x, _y;

        public RiemersmaDither(Image image, ColorOctree tree, S[] output, double diffusion, byte[]? indices)
        {
            _image = image;
            _indices = indices;
            _tree = tree;
            _colors = ForStorage(image, output.AsSpan().ToArray());
            _mask = ErrorMask(tree);
            (_width, _height, _channels, _cmyk) = (image.Width, image.Height, image.Channels, image.ColorChannels == 4);
            double weight = 1.0;
            for (int i = 0; i < Queue; i++)
            {
                _weights[i] = Vector256.Create(1.0 / 16.0 * diffusion * Quantum.SafeReciprocal(weight));
                weight *= Math.Exp(Math.Log(16.0) / 15.0);
            }
        }

        public void Run()
        {
            int extent = Math.Max(_width, _height), level = 0;
            while (1 << level < extent) level++;
            Span<float> pixels = _image.MutablePixels;
            if (level > 0) Curve(pixels, level, Direction.North);
            Visit(pixels, Direction.None);
        }

        private void Visit(Span<float> pixels, Direction direction)
        {
            if ((uint)_x < (uint)_width && (uint)_y < (uint)_height)
            {
                int position = _y * _width + _x;
                P pixel = ColorOctree.Associate(LoadPixel(pixels, position, _channels, _cmyk), _tree.AssociateAlpha);
                ReadOnlySpan<P> errors = _errors.AsSpan(_head, Queue), weights = _weights.AsSpan(0, Queue);
                for (int i = 0; i < Queue; i++) pixel = Vector256.MultiplyAddEstimate(weights[i], errors[i], pixel);
                S narrowed = ColorOctree.Narrow(ColorOctree.Clamp(pixel));
                pixel = ColorOctree.Widen(narrowed);
                int index = _tree.FindCached(pixel, narrowed);
                Store(pixels, position, _channels, _colors[index]);
                if (_indices is not null) _indices[position] = (byte)index;
                P error = (pixel - _tree.AssociatedColor(index)) & _mask;
                _errors[_head] = error;
                _errors[_head + Queue] = error;
                _head = (_head + 1) & (Queue - 1);
            }
            switch (direction)
            {
                case Direction.West: _x--; break;
                case Direction.East: _x++; break;
                case Direction.North: _y--; break;
                case Direction.South: _y++; break;
            }
        }

        private void Curve(Span<float> pixels, int level, Direction direction)
        {
            if (level == 6) Cancellation.Check();
            // A square of the curve that lies outside the image only moves the cursor.
            int extent = (1 << level) - 1, x = _x, y = _y;
            if (direction is Direction.East or Direction.South) (x, y) = (x - extent, y - extent);
            if (x >= _width || y >= _height || x + extent < 0 || y + extent < 0)
            {
                switch (direction)
                {
                    case Direction.West: _y += extent; break;
                    case Direction.East: _y -= extent; break;
                    case Direction.North: _x += extent; break;
                    default: _x -= extent; break;
                }
                return;
            }
            (Direction before, Direction forward, Direction after) = direction switch
            {
                Direction.West => (Direction.North, Direction.East, Direction.South),
                Direction.East => (Direction.South, Direction.West, Direction.North),
                Direction.North => (Direction.West, Direction.South, Direction.East),
                _ => (Direction.East, Direction.North, Direction.West),
            };
            if (level == 1)
            {
                Visit(pixels, forward);
                Visit(pixels, after);
                Visit(pixels, direction);
                return;
            }
            Curve(pixels, level - 1, before);
            Visit(pixels, forward);
            Curve(pixels, level - 1, direction);
            Visit(pixels, after);
            Curve(pixels, level - 1, direction);
            Visit(pixels, direction);
            Curve(pixels, level - 1, after);
        }
    }

    // ---- posterize

    /// <summary>PosterizeImage(): keeps <paramref name="levels"/> values per channel.</summary>
    public static void Posterize(Image image, int levels, DitherMethod dither)
    {
        int bits = PointMap.UpdateBits(image);
        bool masked = bits != (1 << image.Channels) - 1;
        if (dither != DitherMethod.None && levels is > 1 and < 17 && !masked)
        {
            using Image map = LevelMap(image, levels);
            Remap(image, map, new(Dither: dither));
            return;
        }
        PointMap.ApplyDouble(image, new PosterizeOperation(levels));
        if (!masked) Quantize(image, new((int)Math.Min(levels > 40 ? 65536L : (long)levels * levels * levels, 65536L), Dither: dither));
    }

    /// <summary>An image holding every combination of the levels.</summary>
    private static Image LevelMap(Image image, int levels)
    {
        int columns = 1, n = image.Channels;
        for (int c = 0; c < n; c++) columns *= levels;
        Image map = image.CloneEmpty(columns, 1);
        double scale = Quantum.Range / (levels - 1.0);
        Span<float> row = map.MutableRow(0);
        for (int x = 0; x < columns; x++)
            for (int c = 0, rest = x; c < n; c++, rest /= levels) row[x * n + c] = (float)(scale * (rest % levels));
        return map;
    }

    private readonly struct PosterizeOperation(int levels) : IDoubleOperation
    {
        private readonly V _steps = Vector512.Create(levels - 1.0), _divisor = Vector512.Create(Math.Max(levels - 1.0, 1.0));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public V Invoke(V sample)
        {
            V v = Vector512.Create(Quantum.Scale) * sample * _steps, floor = Vector512.Floor(v), ceiling = Vector512.Ceiling(v);
            V rounded = Vector512.ConditionalSelect(Vector512.LessThan(v - floor, ceiling - v), floor, ceiling);
            return Vector512.Create((double)Quantum.Range) * rounded / _divisor;
        }
    }

    // ---- k-means

    /// <summary>KmeansImage(): starts from the quantized colours and moves them to the mean of the pixels they attract.</summary>
    public static void Kmeans(Image image, int colors, int iterations, double tolerance)
    {
        if (colors <= 0 || iterations <= 0) return;
        double[] means;
        bool[]? opaque = null;
        int count;
        if (image.Attributes.Artifacts.TryGetValue("kmeans:seed-colors", out string? seeds)) (means, opaque, count) = SeedColors(image, seeds, colors);
        else
        {
            int depth = 1;
            for (int c = colors; c != 0; c >>= 2) depth++;
            using ColorOctree tree = new(new(colors, Dither: DitherMethod.None, Colorspace: image.Colorspace), depth, colors);
            tree.Classify(image);
            tree.Reduce();
            tree.DefineColormap();
            count = tree.ColormapLength;
            means = new double[KmeansClusters.Components * KmeansClusters.PaddedLength(count)];
            for (int i = 0; i < count; i++)
                for (int c = 0; c < 4; c++) means[c * KmeansClusters.PaddedLength(count) + i] = tree.Colormap[i][c];
        }
        using KmeansClusters clusters = new(image, means, count, opaque);
        double previous = 0.0;
        for (int n = 0; n < iterations; n++)
        {
            double distortion = clusters.Iterate();
            image.Rewrite(); // it stored indexes
            if (Math.Abs(distortion - previous) <= tolerance) break;
            previous = distortion;
        }
        clusters.Store();
    }

    private static (double[] Means, bool[] Opaque, int Count) SeedColors(Image image, string seeds, int count)
    {
        if (count > ColorOctree.MaxColormap) throw new MagickException($"unable to create a colormap of {count} colors");
        bool[] opaque = new bool[count];
        int stride = KmeansClusters.PaddedLength(count);
        double[] means = new double[KmeansClusters.Components * stride];
        string[] names = seeds.Split(';');
        for (int i = 0; i < count; i++)
        {
            PixelColor c = i < names.Length ? ColorParser.Parse(names[i])
                : new(Random.Shared.NextDouble() * Quantum.Range, Random.Shared.NextDouble() * Quantum.Range,
                    Random.Shared.NextDouble() * Quantum.Range, image.HasAlpha ? Random.Shared.NextDouble() * Quantum.Range : Quantum.Range,
                    image.ColorChannels == 4 ? Random.Shared.NextDouble() * Quantum.Range : 0, HasAlpha: image.HasAlpha);
            opaque[i] = !c.HasAlpha;
            (means[i], means[stride + i], means[2 * stride + i], means[3 * stride + i], means[4 * stride + i])
                = (c.Red, c.Green, c.Blue, c.HasAlpha ? c.Alpha : Quantum.Range, c.Black);
        }
        return (means, opaque, count);
    }

    // ---- unique colours

    /// <summary>UniqueImageColors(): one row with each colour once, in the order of the histogram tree.</summary>
    public static void UniqueColors(Image image)
    {
        using ColorSet set = new(image);
        Image result = image.CloneEmpty(set.Count, 1);
        set.CopyTo(result.MutableRow(0));
        Rect page = ImageGeometry.ScalePage(image, set.Count, 1);
        image.ReplacePixels(result);
        image.Attributes.Page = page;
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Colormap = null;
    }
}
