using System.Globalization;
using MagickSharp.Coders;

namespace MagickSharp.Operators;

/// <summary>-preview: PreviewImage() of MagickCore/visual-effects.c, nine small pictures with an effect of growing strength.</summary>
internal static class PreviewSheet
{
    private const int Tiles = 9;

    public static void Apply(Image image, string type)
    {
        type = type.Replace("-", "").Replace("_", "").ToLowerInvariant();
        string name = Listings.List("Preview").Split('\n').FirstOrDefault(n => n.Equals(type, StringComparison.OrdinalIgnoreCase))
            ?? throw new MagickException($"unrecognized preview type '{type}'");
        type = name.ToLowerInvariant();
        Rect size = new(0, 0, image.Width, image.Height);
        Geometry.ParseMeta("204x204+10+10", ref size);
        List<Image> tiles = [];
        try
        {
            // How strong the effect is, in the units of each.
            double degrees = 0, gamma = -0.2f, percentage = 12.5, radius = 0, sigma = 1, threshold = 0;
            int colors = 2;
            Image original = image;
            for (int i = 0; i < Tiles; i++)
            {
                Image tile = image.Clone();
                tiles.Add(tile);
                Resize.Thumbnail(tile, size.Width, size.Height);
                tile.Attributes.Properties["label"] = "%f\n%G\n%b";
                if (i == Tiles / 2)
                {
                    tile.Attributes.MatteColor = PixelColor.FromBytes(0xdf, 0xdf, 0xdf);
                    continue;
                }
                string label;
                switch (type)
                {
                    case "rotate":
                        degrees += 45;
                        Run(tile, "-rotate", N(degrees));
                        label = $"rotate {G(degrees)}";
                        break;
                    case "shear":
                        degrees += 5;
                        Run(tile, "-shear", $"{N(degrees)}x{N(degrees)}");
                        label = $"shear {G(degrees)}x{G(degrees)}";
                        break;
                    case "roll":
                        int x = (i + 1) * tile.Width / Tiles, y = (i + 1) * tile.Height / Tiles;
                        Transform.Roll(tile, x, y);
                        label = $"roll +{x}x+{y}";
                        break;
                    case "hue": label = Modulate($"100,100,{G(2 * percentage)}"); break;
                    case "saturation": label = Modulate($"100,{G(2 * percentage)}"); break;
                    case "brightness": label = Modulate(G(2 * percentage)); break;
                    case "spiff":
                        for (int k = 0; k <= i; k++) Run(tile, "-contrast");
                        label = $"contrast ({i + 1})";
                        break;
                    case "dull":
                        for (int k = 0; k <= i; k++) Run(tile, "+contrast");
                        label = $"+contrast ({i + 1})";
                        break;
                    case "grayscale":
                        colors <<= 1;
                        Run(tile, "-colors", N(colors), quantize: "gray");
                        label = $"-colorspace gray -colors {colors}";
                        break;
                    case "quantize":
                        colors <<= 1;
                        Run(tile, "-colors", N(colors));
                        label = $"colors {colors}";
                        break;
                    case "despeckle":
                        for (int k = 0; k <= i; k++) Run(tile, "-despeckle");
                        label = $"despeckle ({i + 1})";
                        break;
                    case "reducenoise":
                        Run(tile, "-statistic", "NonPeak", $"{(int)radius}x{(int)radius}");
                        label = $"noise {G(radius)}";
                        break;
                    case "addnoise":
                        (string noise, string shown) = i switch
                        {
                            0 => ("Uniform", "uniform"),
                            1 => ("Gaussian", "gaussian"),
                            2 => ("Multiplicative", "multiplicative"),
                            3 => ("Impulse", "impulse"),
                            5 => ("Laplacian", "laplacian"),
                            6 => ("Poisson", "Poisson"),
                            _ => ("Random", "random"),
                        };
                        Run(tile, "+noise", noise);
                        label = $"+noise {shown}";
                        break;
                    case "sharpen":
                        Run(tile, "-sharpen", $"{N(radius)}x{N(sigma)}");
                        label = $"sharpen {G(radius)}x{G(sigma)}";
                        break;
                    case "blur":
                        Run(tile, "-blur", $"{N(radius)}x{N(sigma)}");
                        label = $"blur {G(radius)}x{G(sigma)}";
                        break;
                    case "threshold":
                        double level = percentage * (Quantum.Range + 1.0) / 100.0;
                        Run(tile, "-threshold", N(level));
                        label = $"threshold {G(level)}";
                        break;
                    case "edgedetect":
                        Run(tile, "-edge", N(radius));
                        label = $"edge {G(radius)}";
                        break;
                    case "spread":
                        Run(tile, "-spread", N(radius));
                        label = $"spread {G(radius)}";
                        break;
                    case "solarize":
                        double limit = Quantum.Range * percentage / 100.0;
                        Run(tile, "-solarize", N(limit));
                        label = $"solarize {G(limit)}";
                        break;
                    case "shade":
                        degrees += 10;
                        Run(tile, "-shade", $"{N(degrees)}x{N(degrees)}");
                        label = $"shade {G(degrees)}x{G(degrees)}";
                        break;
                    case "raise":
                        int edge = 2 * i + 2, shift = (i - 1) / 2;
                        Run(tile, "-raise", $"{edge}x{edge}");
                        label = $"raise {edge}x{edge}+{shift}+{shift}";
                        break;
                    case "segment":
                        threshold += 0.4;
                        Run(tile, "-segment", $"{N(threshold)}x{N(threshold)}");
                        label = $"segment {G(threshold)}x{G(threshold)}";
                        break;
                    case "swirl":
                        Run(tile, "-swirl", N(degrees));
                        label = $"swirl {G(degrees)}";
                        degrees += 45;
                        break;
                    case "implode":
                        degrees += 0.1;
                        Run(tile, "-implode", N(degrees));
                        label = $"implode {G(degrees)}";
                        break;
                    case "wave":
                        degrees += 5;
                        Run(tile, "-wave", $"{N(0.5 * degrees)}x{N(2 * degrees)}");
                        label = $"wave {G(0.5 * degrees)}x{G(2 * degrees)}";
                        break;
                    case "oilpaint":
                        Run(tile, "-paint", $"{N(radius)}x{N(sigma)}");
                        label = $"paint {G(radius)}x{G(sigma)}";
                        break;
                    case "charcoal":
                        Run(tile, "-charcoal", $"{N(radius)}x{N(sigma)}");
                        label = $"charcoal {G(radius)}x{G(sigma)}";
                        break;
                    case "jpeg":
                        label = Compress(ref tile, (int)percentage);
                        tiles[^1] = tile;
                        break;
                    default:
                        gamma += 0.4;
                        Enhancement.GammaMap(tile, gamma);
                        label = $"gamma {G(gamma)}";
                        break;
                }
                percentage += 12.5;
                radius += 0.5;
                sigma += 0.25;
                // The original only takes the flag away. The montage finds the channel again unless it resizes the picture.
                Rect fitted = new(0, 0, tile.Width, tile.Height);
                Geometry.ParseMeta("204x204+10+10", ref fitted);
                if (tile.Width != fitted.Width || tile.Height != fitted.Height) tile.RemoveAlphaChannel();
                tile.Attributes.Properties["label"] = label;

                string Modulate(string factor)
                {
                    Run(tile, "-modulate", factor);
                    return $"modulate {factor}";
                }
            }
            List<Image> pages = Montage.Create(tiles, new() { Geometry = "204x204+10+10", Tile = "3x3", Frame = "15x15+3+3", Shadow = true, Drawing = Fresh(image) });
            using Image page = pages[0];
            foreach (Image other in pages.Skip(1)) other.Dispose();
            page.Attributes.Montage = page.Attributes.MontageDirectory = null;
            image.ReplacePixels(page);
            image.Attributes = page.Attributes;
        }
        finally { foreach (Image tile in tiles) tile.Dispose(); }
    }

    private static string G(double v) => CFormat.G(v);
    private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Settings as if nothing had been set.</summary>
    private static MagickSettings Fresh(Image image)
    {
        MagickSettings settings = new();
        if (image.Attributes.Seed is { } seed) settings.Options["seed"] = seed;
        return settings;
    }

    private static void Run(Image tile, string option, string first = "", string second = "", string? quantize = null)
    {
        MagickSettings settings = Fresh(tile);
        if (quantize is not null) settings.Options["quantize"] = quantize;
        if (!OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry)) throw new MagickException($"unrecognized option `{option}'");
        PipelineContext context = new() { Images = [tile], Settings = settings };
        entry.Run(context, new(option, [first, second], settings));
        if (context.Images.Count > 0 && !ReferenceEquals(context.Images[0], tile)) tile.ReplacePixels(context.Images[0]);
    }

    /// <summary>Stores the picture as JPEG and reads it again.</summary>
    private static string Compress(ref Image tile, int quality)
    {
        MagickSettings settings = Fresh(tile);
        settings.Quality = quality;
        System.Buffers.ArrayBufferWriter<byte> stream = new();
        ImageFile.Write([tile], stream, "JPEG", settings);
        List<Image> read = ImageFile.Read(stream.WrittenMemory, "JPEG", settings);
        Image old = tile;
        tile = read[0];
        old.Dispose();
        long size = stream.WrittenCount;
        return size >= 1 << 20 ? $"quality {quality}\n{G(size / 1024.0 / 1024.0)}mb " : size >= 1024 ? $"quality {quality}\n{G(size / 1024.0)}kb " : $"quality {quality}\n{size}b ";
    }
}
