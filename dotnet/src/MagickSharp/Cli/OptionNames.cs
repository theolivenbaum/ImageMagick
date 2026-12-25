using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>Values of options that are one of a set of names, which the older programs check before they read anything.</summary>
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

    /// <summary>What "montage" knows.</summary>
    public static readonly HashSet<string> Montage = new(StringComparer.OrdinalIgnoreCase)
    {
        "adaptive-sharpen", "adjoin", "affine", "alpha", "annotate", "authenticate", "auto-orient", "background",
        "blue-primary", "blur", "border", "bordercolor", "borderwidth", "cache", "caption", "channel", "clone", "coalesce",
        "colors", "colorspace", "comment", "compose", "composite", "compress", "concurrent", "crop", "debug", "define",
        "delay", "delete", "density", "depth", "display", "dispose", "distort", "dither", "draw", "duplicate", "duration",
        "encoding", "endian", "extent", "extract", "family", "fill", "filter", "flatten", "flip", "flop", "font", "format",
        "frame", "gamma", "geometry", "gravity", "green-primary", "help", "identify", "insert", "interlace", "interpolate",
        "kerning", "label", "layers", "limit", "list", "log", "matte", "mattecolor", "mode", "monitor", "monochrome", "noop",
        "page", "pointsize", "polaroid", "precision", "profile", "quality", "quantize", "quiet", "red-primary",
        "regard-warnings", "render", "repage", "resize", "reverse", "rotate", "sampling-factor", "scale", "scenes", "seed",
        "set", "shadow", "sharpen", "shuffle", "size", "strip", "stroke", "strokewidth", "support", "swap", "synchronize",
        "taint", "texture", "thumbnail", "tile", "tile-offset", "tint", "title", "transform", "transparent",
        "transparent-color", "transpose", "treedepth", "trim", "type", "units", "unsharp", "verbose", "version",
        "virtual-pixel", "white-point",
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

    public static bool TryGet(string name, out (string List, string Wrong) set) => Options.TryGetValue(name, out set);

    /// <summary>Of these, the ones that the "magick" program does not check.</summary>
    private static readonly HashSet<string> Unchecked = new(StringComparer.OrdinalIgnoreCase)
    {
        "annotate", "clone", "copy", "delete", "duration", "extract", "features", "floodfill", "gaussian", "local-contrast",
        "median", "mode", "noise", "perceptible", "poly", "size", "treedepth",
    };

    /// <summary>Says what is wrong with an argument that must hold a number, or null.</summary>
    public static string? CheckNumber(string program, string option, string value)
    {
        string name = option[1..];
        bool montage = program == "montage";
        if (option[0] != '-' || !Numbers.Contains(name) && !(montage && name.Equals("tile", StringComparison.OrdinalIgnoreCase))
            || montage && name.ToLowerInvariant() is "mode" or "shadow" || Geometry.Parse(value, out _) != GeometryFlags.None) return null;
        if (program == "magick") return Unchecked.Contains(name) || value.Contains("%[") ? null : $"invalid argument for option '{option}' '{value}'";
        if (program == "mogrify") return $"invalid argument for option '{value}': {option}";
        // The original has overwritten the name by then.
        return $"invalid argument for option '{(montage && name.ToLowerInvariant() is "border" or "frame" or "tile" ? "-sans" : option)}': {value}";
    }

    /// <summary>Throws for a name that does not exist, or for something else where a number belongs.</summary>
    public static void Check(string program, string option, string? value)
    {
        if (value is not null && CheckNumber(program, option, value) is { } problem) throw new MagickException(problem);
        if (option[0] != '-' || value is null || !Options.TryGetValue(option[1..], out (string List, string Wrong) set)) return;
        // Names may be numbers, too, and some may be joined.
        if (value.Length > 0 && char.IsAsciiDigit(value[0]) || value.Contains(',') || Names(set.List, value)) return;
        string wrong = (program, option.ToLowerInvariant()) switch
        {
            ("montage", "-compress") => "unrecognized compress type",
            ("convert", "-shuffle") => "unrecognized image orientation",
            ("mogrify", "-intensity") => "UnrecognizedPixelIntensityMethod",
            _ => set.Wrong,
        };
        throw new MagickException(program == "magick" ? $"{wrong} '{option}' '{value}'" : $"{wrong} `{value}'");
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
