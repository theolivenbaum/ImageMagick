using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>Values of options that are one of a set of names, and options that need a number.</summary>
internal static class OptionNames
{
    private static readonly Dictionary<string, (string List, string Wrong)> Options = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alpha"] = ("Alpha", "UnrecognizedAlphaChannelOption"),
        ["auto-threshold"] = ("AutoThreshold", "UnrecognizedThresholdMethod"),
        ["channel"] = ("Channel", "unrecognized channel type"),
        ["colorspace"] = ("Colorspace", "unrecognized colorspace"),
        ["complex"] = ("Complex", "UnrecognizedComplexOperator"),
        ["compose"] = ("Compose", "unrecognized compose operator"),
        ["compress"] = ("Compress", "unrecognized image compression"),
        ["debug"] = ("Debug", "unrecognized event type"),
        ["direction"] = ("Direction", "unrecognized direction type"),
        ["dispose"] = ("Dispose", "unrecognized dispose method"),
        ["distort"] = ("Distort", "unrecognized distortion method"),
        ["dither"] = ("Dither", "unrecognized dither method"),
        ["endian"] = ("Endian", "unrecognized endian type"),
        ["evaluate-sequence"] = ("Evaluate", "unrecognized evaluate operator"),
        ["evaluate"] = ("Evaluate", "unrecognized evaluate operator"),
        ["filter"] = ("Filter", "unrecognized image filter"),
        ["function"] = ("Function", "unrecognized function"),
        ["gravity"] = ("Gravity", "unrecognized gravity type"),
        ["intensity"] = ("PixelIntensity", "UnrecognizedIntensityMethod"),
        ["intent"] = ("Intent", "unrecognized intent type"),
        ["interlace"] = ("Interlace", "unrecognized interlace type"),
        ["interpolate"] = ("Interpolate", "unrecognized interpolate method"),
        ["layers"] = ("Layers", "UnrecognizedLayerMethod"),
        ["limit"] = ("Resource", "unrecognized resource type"),
        ["metric"] = ("Metric", "unrecognized metric type"),
        ["orient"] = ("Orientation", "unrecognized image orientation"),
        ["preview"] = ("Preview", "unrecognized preview type"),
        ["quantize"] = ("Colorspace", "unrecognized colorspace"),
        ["shuffle"] = ("Shuffle", "UnrecognizedImageShuffle"),
        ["sparse-color"] = ("SparseColor", "unrecognized sparse color method"),
        ["statistic"] = ("Statistic", "UnrecognizedStatisticType"),
        ["storage-type"] = ("Storage", "unrecognized storage type"),
        ["stretch"] = ("Stretch", "unrecognized style type"),
        ["style"] = ("Style", "unrecognized style type"),
        ["type"] = ("Type", "unrecognized image type"),
        ["units"] = ("Units", "unrecognized units type"),
        ["virtual-pixel"] = ("VirtualPixel", "unrecognized virtual pixel method"),
    };

    /// <summary>Names that the original accepts without listing them.</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "Alpha Reset", "Compose Add", "Compose CopyOpacity", "Compose Divide", "Compose Minus", "Compose Subtract", "Compose Threshold",
        "Distort Bilinear", "Distort Cylinder2Plane", "Distort Plane2Cylinder", "Filter Hanning", "Filter Welsh",
        "Interpolate NearestNeighbor", "Morphology Voronoi", "VirtualPixel Constant",
    };

    /// <summary>Options whose first argument must hold a number.</summary>
    private static readonly HashSet<string> Numbers = new(StringComparer.OrdinalIgnoreCase)
    {
        "adaptive-blur", "adaptive-resize", "adaptive-sharpen", "affine", "annotate", "attenuate", "bias", "bilateral-blur",
        "black-threshold", "blend", "blue-primary", "blue-shift", "blur", "border", "borderwidth", "brightness-contrast",
        "canny", "charcoal", "chop", "clahe", "colorize", "colors", "connected-components", "contrast-stretch", "copy",
        "crop", "cycle", "delay", "delete", "density", "depth", "deskew", "displace", "dissimilarity-threshold", "dissolve",
        "duplicate", "duration", "edge", "emboss", "extent", "extract", "features", "floodfill", "frame", "fuzz", "gamma",
        "gaussian", "gaussian-blur", "geometry", "green-primary", "guided-filter", "hough-lines", "implode", "insert",
        "interline-spacing", "interpolative-resize", "interword-spacing", "kerning", "kmeans", "kuwahara", "lat", "level",
        "linear-stretch", "liquid-rescale", "local-contrast", "loop", "mean-shift", "median", "mode", "modulate", "morph",
        "motion-blur", "noise", "paint", "perceptible", "pointsize", "polaroid", "poly", "posterize", "precision", "quality",
        "raise", "random-threshold", "range-threshold", "red-primary", "region", "repage", "resample", "reshape", "resize",
        "roll", "rotate", "rotational-blur", "sample", "sampling-factor", "scale", "scene", "seed", "segment",
        "selective-blur", "sepia-tone", "shade", "shadow", "sharpen", "shave", "shear", "sigmoidal-contrast",
        "similarity-threshold", "size", "sketch", "smush", "solarize", "splice", "spread", "stegano", "stereo",
        "strokewidth", "support", "swap", "swirl", "threshold", "thumbnail", "tile-offset", "tint", "treedepth", "unsharp",
        "vignette", "watermark", "wave", "wavelet-denoise", "white-point", "white-threshold",
    };

    /// <summary>GetNextToken()</summary>
    public static string FirstToken(string value)
    {
        int p = 0;
        return Kernel.NextToken(value, ref p);
    }

    /// <summary>
    /// What the older programs look up at once: the first of the names, which may be joined by commas. For channels all count.
    /// </summary>
    public static bool IsName(string list, string value)
    {
        if (value.Length == 0) return false;
        if (list == "Channel") return Names(list, value);
        if (list == "Metric") return value.Split(value.Contains('|') ? '|' : ',').All(n => Names(list, n.Trim().TrimStart('!')));
        if (list is "Morphology" or "PixelChannel")
        {
            value = FirstToken(value);
            if (list == "PixelChannel" && (value is ";" or "|" || int.TryParse(value, out int n) && n is >= 0 and < 64)) return true;
        }
        int end = value.AsSpan().IndexOfAny(value.Contains('|') ? '|' : ',', ' ');
        string name = (end < 0 ? value : value[..end]).TrimStart('!');
        return name.Length > 0 && Names(list, name);
    }

    public static bool TryGet(string name, out (string List, string Wrong) set) => Options.TryGetValue(name, out set);

    /// <summary>Of these, the ones that are not checked.</summary>
    private static readonly HashSet<string> Unchecked = new(StringComparer.OrdinalIgnoreCase)
    {
        "annotate", "clone", "copy", "delete", "duration", "extract", "features", "floodfill", "gaussian", "local-contrast",
        "median", "mode", "noise", "perceptible", "poly", "size", "treedepth",
    };

    /// <summary>Says what is wrong with an argument that must hold a number for the "magick" program, or null.</summary>
    public static string? CheckNumber(string option, string value)
    {
        string name = option[1..];
        return option[0] == '-' && Numbers.Contains(name) && !Unchecked.Contains(name) && !value.Contains("%[") && Geometry.Parse(value, out _) == GeometryFlags.None
            ? $"invalid argument for option '{option}' '{value}'" : null;
    }

    /// <summary>Throws for a name that does not exist, or for something else where a number belongs.</summary>
    public static void Check(string option, string value)
    {
        if (CheckNumber(option, value) is { } problem) throw new MagickException(problem);
        if (option[0] == '-' && Options.TryGetValue(option[1..], out (string List, string Wrong) set) && !value.Contains(',') && !Names(set.List, value))
            throw new MagickException($"{set.Wrong} '{option}' '{value}'");
    }

    /// <summary>ParseCommandOption(): whether a list has a name. Some lists have numbers, too, and names that they do not show.</summary>
    public static bool Names(string list, string value)
    {
        if (value.Equals("undefined", StringComparison.OrdinalIgnoreCase)) return true;
        if (list == "Resource") return value.ToLowerInvariant() is "area" or "disk" or "file" or "height" or "list-length" or "listlength" or "map" or "memory" or "thread" or "throttle" or "time" or "width";
        if (value.Length > 0 && Hidden.Contains(list + " " + value.Replace("-", "").Replace("_", ""))) return true;
        if (list != "Channel") return Listings.Knows(list, value);
        try { OptionParser.Channels(value); return true; }
        catch (MagickException) { return false; }
    }
}
