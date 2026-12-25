using System.Collections.Frozen;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// How the older programs read their options: which each of them knows, how many arguments it takes, and what is checked at
/// once. Taken from the parsers in deprecate.c, mogrify.c, identify.c, compare.c, composite.c, montage.c and stream.c.
/// </summary>
internal static class ToolOptions
{
    /// <summary>
    /// Steps | programs | options. The programs are c convert, m mogrify, i identify, p compare, o composite, w montage and
    /// n stream. Steps: P ends here for the plus form, Q for the minus form; A takes an argument, which must be N a number,
    /// S scene numbers, U a limit, K a kernel, L a log format, D (plus form) a defined option, E:list:message a name of a list;
    /// +E the same for the plus form only; R ends at a registry entry; S first: messages call the option "sans"; T ends outside parentheses.
    /// </summary>
    private const string Table =
        """
        | c | combine fft ift
        | ci | moments ping
        | cm | append auto-gamma auto-level average black-point-compensation clamp clut compare contrast deconstruct despeckle
        | cm | enhance equalize hald-clut integral magnify maximum minimum mosaic normalize sort-pixels transverse
        | cm | unique-colors white-balance
        | cmi | antialias clip
        | cmiow | strip
        | cmipo | negate
        | cmipow | matte
        | cmipown | concurrent monitor quiet regard-warnings verbose
        | cmipw | auto-orient
        | cmow | monochrome noop render transform
        | cmp | separate
        | cmpown | identify synchronize taint
        | cmpw | adjoin trim
        | cmw | coalesce composite flatten flip flop reverse transpose
        | i | unique
        | m | dft idft sort
        | n | respect-parentheses
        | o | tile
        A | cm | fx level-colors opaque
        A | cmi | clip-path
        A | cmpo | write
        A | cmpow | profile
        A | cmw | transparent
        A | cow | support
        A +E:Noise:NoiseType P N | cm | noise
        A D | cmipown | define
        A E:Distort:DistortMethod A | cmpw | distort
        A E:Morphology:MorphologyMethod A K | cm | morphology
        A E:SparseColor:SparseColorMethod A | cm | sparse-color
        A N | cm | adaptive-blur adaptive-resize connected-components contrast-stretch gaussian gaussian-blur linear-stretch
        A N | cm | liquid-rescale local-contrast raise rotational-blur selective-blur shade shear smush wave wavelet-denoise
        A N | cmiw | gamma
        A N | cmo | sharpen
        A N | cmp | brightness-contrast level sigmoidal-contrast
        A N | cmpow | rotate
        A N | cmw | adaptive-sharpen
        A N | m | blue-shift blur interpolative-resize kmeans kuwahara unsharp
        A P A | cmipwn | set
        P | p | subimage-search
        P A | cipow | format
        P A | cm | box cdl color-threshold ordered-dither print remap tile undercolor weight
        P A | cmi | clip-mask mask
        P A | cmipown | authenticate
        P A | cmn | map
        P A | cmo | process
        P A | cmow | bordercolor comment display encoding font label page
        P A | cmp | read-mask write-mask
        P A | cmpo | decipher encipher
        P A | cmpow | background
        P A | cmpown | transparent-color
        P A | cmw | caption draw family fill mattecolor stroke texture
        P A | m | affine path
        P A | p | highlight-color lowlight-color passphrase
        P A | w | title
        P A E:Alpha:AlphaChannelOption | cmipow | alpha
        P A E:AutoThreshold:ThresholdMethod | cm | auto-threshold
        P A E:Channel:ChannelType | cmipown | channel
        P A E:Colorspace:Colorspace | cmipown | colorspace
        P A E:Colorspace:Colorspace | cmpown | quantize
        P A E:Complex:ComplexOperator | c | complex
        P A E:Compose:ComposeOperator | cmpow | compose
        P A E:Compress:CompressType | w | compress
        P A E:Compress:ImageCompression | cmpon | compress
        P A E:Direction:DirectionType | cm | direction
        P A E:Dispose:DisposeMethod | cmow | dispose
        P A E:Dither:DitherMethod | cmow | dither
        P A E:Endian:EndianType | cmiow | endian
        P A E:Evaluate:EvaluateOperator | cm | evaluate-sequence
        P A E:Evaluate:EvaluateOperator A N | cm | evaluate
        P A E:Filter:ImageFilter | cmow | filter
        P A E:Function:Function A | cm | function
        P A E:Gravity:GravityType | cmpow | gravity
        P A E:Illuminant:IlluminantMethod | cm | illuminant
        P A E:Intent:IntentType | cm | intent
        P A E:Interlace:InterlaceType | cmipown | interlace
        P A E:Interpolate:InterpolateMethod | cmiown | interpolate
        P A E:Layers:LayerMethod | cmw | layers
        P A E:Debug:EventType | cmipown | debug
        P A E:Metric:MetricType | cmp | metric
        P A E:Orientation:ImageOrientation | cm | orient
        P A E:PixelChannel:ChannelType | cm | channel-fx
        P A E:PixelIntensity:IntensityMethod | c | intensity
        P A E:PixelIntensity:IntensityMethod | cmi | grayscale
        P A E:PixelIntensity:PixelIntensityMethod | m | intensity
        P A E:Preview:PreviewType | c | preview
        P A E:Units:UnitsType | cmiow | units
        P A E:Resource:ResourceType A U | cmipown | limit
        P A E:Shuffle:ImageOrientation | c | shuffle
        P A E:Shuffle:ImageShuffle | w | shuffle
        P A E:Statistic:StatisticType A N | cm | statistic
        P A E:Storage:StorageType | n | storage-type
        P A E:Stretch:StyleType | cm | stretch
        P A E:Style:StyleType | cm | style
        P A E:Type:ImageType | cmpow | type
        P A E:VirtualPixel:VirtualPixelMethod | cmipown | virtual-pixel
        P A E:WordBreak:Argument | cm | word-break
        P A K | cm | color-matrix convolve
        P A L | cmipown | log
        P A N | c | bench blue-shift kmeans kuwahara
        P A N | cm | attenuate bias bilateral-blur black-threshold canny charcoal chop clahe colorize cycle deskew edge emboss
        P A N | cm | frame guided-filter hough-lines implode interline-spacing interword-spacing lat loop mean-shift median
        P A N | cm | mode modulate morph motion-blur paint perceptible poly posterize random-threshold range-threshold region
        P A N | cm | resample reshape roll sample segment sepia-tone shadow sketch solarize splice spread swirl threshold
        P A N | cm | vignette white-threshold
        P A N | cmi | features
        P A N | cmiow | green-primary
        P A N | cmip | fuzz
        P A N | cmipown | cache density depth duration sampling-factor seed size
        P A N | cmipw | crop precision
        P A N | cmo | border scene shave
        P A N | cmow | blue-primary colors geometry pointsize red-primary swap thumbnail treedepth white-point
        P A N | cmpow | quality repage resize
        P A N | cmpown | extract
        P A N | cmw | delay duplicate extent kerning polaroid scale strokewidth tile-offset tint
        P A N | cow | affine blur unsharp
        P A N | cw | insert
        P A N | i | support
        P A N | o | blend displace dissolve distort stegano stereo watermark
        P A N | p | dissimilarity-threshold similarity-threshold
        P A N | w | borderwidth sharpen
        P A N A | cm | floodfill
        P A N A | cmw | annotate
        P A N A N | cm | copy
        P A R N | m | delete
        P A S | cpw | delete
        P A S | w | scenes
        Q A E:Colorspace:Colorspace | m | combine
        S P A | m | format
        S P A | w | mode
        S P A N | w | border frame tile
        T P A N | w | shadow
        P A S | w | clone
        P A | cmipown | list
        """;

    /// <summary>Messages with a text; the others show their tag.</summary>
    private static readonly FrozenDictionary<string, string> Messages = new Dictionary<string, string>
    {
        ["ChannelType"] = "channel type",
        ["Colorspace"] = "colorspace",
        ["ComposeOperator"] = "compose operator",
        ["CompressType"] = "compress type",
        ["DirectionType"] = "direction type",
        ["DisposeMethod"] = "dispose method",
        ["DistortMethod"] = "distortion method",
        ["DitherMethod"] = "dither method",
        ["EndianType"] = "endian type",
        ["EvaluateOperator"] = "evaluate operator",
        ["EventType"] = "event type",
        ["Function"] = "function",
        ["GravityType"] = "gravity type",
        ["ImageCompression"] = "image compression",
        ["ImageFilter"] = "image filter",
        ["ImageOrientation"] = "image orientation",
        ["ImageType"] = "image type",
        ["IntentType"] = "intent type",
        ["InterlaceType"] = "interlace type",
        ["InterpolateMethod"] = "interpolate method",
        ["MetricType"] = "metric type",
        ["MorphologyMethod"] = "morphology method",
        ["PreviewType"] = "preview type",
        ["ResourceType"] = "resource type",
        ["SparseColorMethod"] = "sparse color method",
        ["StorageType"] = "storage type",
        ["StyleType"] = "style type",
        ["UnitsType"] = "units type",
        ["VirtualPixelMethod"] = "virtual pixel method",
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, string[]> Steps = Read();

    private static FrozenDictionary<string, string[]> Read()
    {
        Dictionary<string, string[]> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in Table.Split('\n'))
        {
            string[] parts = line.TrimEnd('\r').Split('|');
            string[] steps = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (char program in parts[1].Trim())
                foreach (string name in parts[2].Split(' ', StringSplitOptions.RemoveEmptyEntries)) result.Add($"{program} {name}", steps);
        }
        return result.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static char Letter(string program) => program switch
    {
        "convert" => 'c', "mogrify" => 'm', "identify" => 'i', "compare" => 'p', "composite" => 'o', "montage" => 'w', _ => 'n',
    };

    /// <summary>Checks an option and returns the number of its arguments.</summary>
    /// <param name="program">The name of the program.</param>
    /// <param name="option">The option with its sign.</param>
    /// <param name="rest">Everything after it, up to and with the output.</param>
    /// <param name="settings">Finds what has been defined.</param>
    /// <param name="inside">Whether this is inside parentheses, where "montage" takes some of its own options for operators.</param>
    public static int Check(string program, string option, ReadOnlySpan<string> rest, MagickSettings settings, bool inside = false)
    {
        string name = option[1..];
        if (name.StartsWith("respect-parenthes", StringComparison.OrdinalIgnoreCase)) return 0;
        if (!Steps.TryGetValue($"{Letter(program)} {name}", out string[]? steps)) throw new MagickException($"unrecognized option `{option}'");
        int count = 0;
        string value = "", shown = option;
        for (int i = 0; i < steps.Length; i++)
        {
            string step = steps[i];
            switch (step)
            {
                case "P" when option[0] == '+':
                case "Q" when option[0] == '-':
                case "T" when !inside:
                case "R" when value.StartsWith("registry:", StringComparison.OrdinalIgnoreCase): return count;
                case "A":
                    if (count == rest.Length) throw new MagickException($"missing required argument `{shown}'");
                    value = rest[count++];
                    break;
                case "S" when i == 0:
                    if (!inside) shown = option[0] + "sans";
                    break;
                case "N" when Geometry.Parse(value, out _) == GeometryFlags.None:
                case "S" when !PathParts.IsSceneList(value):
                case "K" when Kernel.TryParse(value) is null:
                case "U" when !value.Equals("unlimited", StringComparison.OrdinalIgnoreCase) && !StartsWithNumber(value):
                    throw new MagickException(program == "mogrify" ? $"invalid argument for option '{value}': {shown}" : $"invalid argument for option '{shown}': {value}");
                case "L" when !value.Contains('%'): throw new MagickException($"missing required argument `{shown}'");
                case "D" when option[0] == '+' && settings.Option(value) is null: throw new MagickException($"no such option `{value}'");
                default:
                    if (step[0] != 'E' && !step.StartsWith("+E", StringComparison.Ordinal) || step[0] == '+' && option[0] != '+') break;
                    string[] parts = step.Split(':');
                    if (OptionNames.IsName(parts[1], value)) break;
                    if (parts[1] == "Morphology") value = OptionNames.FirstToken(value);
                    throw new MagickException($"{(Messages.TryGetValue(parts[2], out string? text) ? "unrecognized " + text : "Unrecognized" + parts[2])} `{value}'");
            }
        }
        return count;
    }

    private static bool StartsWithNumber(string text)
    {
        int p = 0;
        Geometry.ReadDouble(text.AsSpan().TrimStart(), ref p);
        return p > 0;
    }
}
