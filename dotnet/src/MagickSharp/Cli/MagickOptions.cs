using System.Collections.Frozen;

namespace MagickSharp;

/// <summary>The options of the "magick" program: how many arguments each takes, and what an argument has to look like.</summary>
internal static class MagickOptions
{
    private static readonly FrozenDictionary<string, int> Counts = Table(
        """
        ±adjoin +affine +affinity +annotate ±antialias ±append +attenuate +authenticate ±auto-gamma ±auto-level ±auto-orient
        ±average +background +bias ±black-point-compensation +black-threshold +blue-primary +blur +bordercolor +box
        +brightness-contrast +cache +caption +channel ±clamp ±clip +clip-mask +clone ±clut ±coalesce +color-threshold
        +colorspace -combine +comment ±compare +compose ±composite +compress ±concurrent ±contrast +debug ±deconstruct +delay
        +delete +density +depth +deskew ±despeckle +direction +dispose +dither +draw +duplicate +encoding +endian ±enhance
        ±equalize -exit +extract +family +features ±fft +fill +filter ±flatten ±flip ±flop +font +format +fuzz +geometry
        +gravity +green-primary ±hald-clut +highlight-color ±identify ±ift +implode +insert ±integral +intensity +intent
        +interlace +interline-spacing +interpolate +interword-spacing +kerning +kuwahara +label +limit +list +local-contrast
        +log +loop +lowlight-color ±magnify +map +mask ±matte +mattecolor ±maximum +metric ±minimum ±moments ±monitor
        ±monochrome ±mosaic ±negate -noop ±normalize +ordered-dither +orient +page +paint ±ping +pointsize +polaroid
        +precision +preview +quality +quantize ±quiet +read-mask +red-primary ±regard-warnings +region +remap ±render +repage
        ±respect-parentheses ±respect-parenthesis ±reverse +sampling-factor ±sans0 +scene +seed ±separate +shade +size
        ±sort-pixels +stereo ±strip +stroke +style -subimage +swap ±synchronize ±taint +texture +threshold +tile +tile-offset
        ±transform +transparent-color ±transpose ±transverse ±trim +type +undercolor ±unique ±unique-colors +units ±verbose
        ±version +view +virtual-pixel +wavelet-denoise ±white-balance +white-point +word-break +write-mask
        """,
        """
        ±adaptive-blur ±adaptive-resize ±adaptive-sharpen -affine -affinity ±alpha -attenuate -authenticate ±auto-threshold
        -background ±bench -bias ±bilateral-blur -black-threshold -blue-primary ±blue-shift -blur ±border -bordercolor -box
        -brightness-contrast -cache ±canny -caption ±cdl -channel -channel-fx ±charcoal ±chop ±clahe -clip-mask ±clip-path
        -clone ±color-matrix -color-threshold ±colorize ±colors -colorspace +combine -comment ±complex -compose -compress
        ±connected-components ±contrast-stretch ±convolve ±crop ±cycle -debug ±decipher ±define -delay -delete -density -depth
        -deskew -direction ±display -dispose -dither -draw -duplicate ±duration ±edge ±emboss ±encipher -encoding -endian
        ±evaluate-sequence ±extent -extract -family -features -fill -filter -font -format ±frame -fuzz ±fx ±gamma ±gaussian
        ±gaussian-blur -geometry -gravity ±grayscale -green-primary ±guided-filter -highlight-color ±hough-lines ±illuminant
        -implode -insert -intensity -intent -interlace -interline-spacing -interpolate ±interpolative-resize
        -interword-spacing -kerning -kmeans -kuwahara -label ±lat ±layers ±level ±level-colors ±linear-stretch ±liquid-rescale
        -list -local-contrast -log -loop -lowlight-color -map -mask -mattecolor ±mean-shift ±median -metric -mode ±modulate
        ±morph ±motion-blur ±noise ±opaque -ordered-dither -orient -page -paint -perceptible -pointsize -polaroid ±poly
        ±posterize -precision -preview ±print ±process ±profile -quality -quantize ±raise ±random-threshold ±range-threshold
        -read -read-mask ±recolor -red-primary -region -remap -repage ±resample ±reshape ±resize ±roll ±rotate
        -rotational-blur ±sample -sampling-factor ±sans ±sans1 ±scale -scene -script -seed ±segment ±selective-blur
        ±sepia-tone +set -shade ±shadow ±sharpen ±shave ±shear ±shuffle ±sigmoidal-contrast -size ±sketch ±smush ±solarize
        +sparse-color ±splice ±spread ±stretch -stroke ±strokewidth -style -swap ±swirl -texture -threshold ±thumbnail -tile
        -tile-offset ±tint ±transparent -transparent-color ±treedepth -type -undercolor -units ±unsharp -view ±vignette
        -virtual-pixel ±wave -wavelet-denoise ±weight -white-point ±white-threshold -word-break ±write -write-mask
        """,
        """
        -annotate ±copy ±distort ±evaluate ±floodfill ±function -limit ±morphology ±sans2 -set -sparse-color ±statistic
        """);

    /// <summary>Reads lists of names for 0, 1 and 2 arguments. A sign says which form is meant, ± stands for both.</summary>
    private static FrozenDictionary<string, int> Table(params string[] lists)
    {
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lists.Length; i++)
            foreach (string entry in lists[i].Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (entry[0] is '-' or '±') counts['-' + entry[1..]] = i;
                if (entry[0] is '+' or '±') counts['+' + entry[1..]] = i;
            }
        return counts.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The number of arguments, or -1 for an option that the program does not have.</summary>
    public static int CountArguments(string option) => Counts.GetValueOrDefault(option, -1);

    /// <summary>Options that go over all images at once.</summary>
    private static readonly FrozenSet<string> OnLists = FrozenSet.ToFrozenSet(
    [
        "-append", "+append", "-average", "-channel-fx", "-clut", "-coalesce", "-combine", "+combine", "-compare", "-complex",
        "-composite", "-copy", "-deconstruct", "-evaluate-sequence", "-fft", "+fft", "-flatten", "-fx", "-hald-clut", "-ift", "+ift",
        "-layers", "+map", "-metric", "-morph", "-mosaic", "-poly", "-process", "+remap", "-shuffle", "-smush", "+smush", "-subimage",
    ], StringComparer.OrdinalIgnoreCase);

    public static bool IsListOperator(string option) => OnLists.Contains(option);

    /// <summary>Options whose arguments are taken as they are, or interpreted by the option itself.</summary>
    private static readonly FrozenSet<string> Verbatim = FrozenSet.ToFrozenSet(
    [
        "format", "annotate", "caption", "cdl", "clip-mask", "comment", "decipher", "define", "encipher", "fx", "label", "log", "print",
        "profile", "read", "read-mask", "remap", "sans", "sans0", "sans1", "sans2", "script", "set", "texture", "tile", "write", "write-mask",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether percent escapes are replaced in the arguments before the option sees them.</summary>
    public static bool IsInterpreted(string option, ReadOnlySpan<string> arguments)
    {
        foreach (string text in arguments)
            if (text.AsSpan().IndexOfAny('%', '\\', '&') >= 0 || text.Length > 0 && (text[0] == '@' || char.IsWhiteSpace(text[0])))
                return !Verbatim.Contains(option[1..]);
        return false;
    }

    /// <summary>What the message about a wrong value says, where the older programs say something else.</summary>
    private static readonly FrozenDictionary<string, (string List, string Wrong)> Values = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
    {
        ["-auto-threshold"] = ("AutoThreshold", "UnrecognizedAutoThresholdMethod"),
        ["+combine"] = ("Colorspace", "unrecognized colorspace"),
        ["-complex"] = ("Complex", "unrecognized evaluate operator"),
        ["+distort"] = ("Distort", "unrecognized distortion method"),
        ["-grayscale"] = ("PixelIntensity", "UnrecognizedIntensityMethod"),
        ["+grayscale"] = ("PixelIntensity", "UnrecognizedIntensityMethod"),
        ["-intensity"] = ("PixelIntensity", "UnrecognizedIntensityType"),
        ["-morphology"] = ("Morphology", "unrecognized function"),
        ["+noise"] = ("Noise", "UnrecognizedNoiseType"),
        ["-shuffle"] = ("Shuffle", "UnrecognizedShuffleMode"),
        ["-word-break"] = ("WordBreak", "invalid argument for option"),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Plus forms and others that need a number here only.</summary>
    private static readonly FrozenSet<string> Numbers = FrozenSet.ToFrozenSet(
    [
        "-annotate", "-copy", "-floodfill", "+floodfill", "+gamma", "-gaussian", "+gaussian", "+level", "-median", "-mode", "-noise", "+raise",
        "+sigmoidal-contrast", "+smush", "+tint", "-tint", "-raise", "-gamma", "-level", "-smush", "-sigmoidal-contrast",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Says what is wrong with the arguments of an option, or null. <paramref name="shown"/> is the option that the message
    /// names, which differs for those that have been replaced.
    /// </summary>
    public static string? Check(string option, string shown, string[] arguments)
    {
        if (option.Equals("+view", StringComparison.OrdinalIgnoreCase)) return $"unrecognized option `{option}'";
        if (arguments.Length == 0) return null;
        string first = arguments[0], last = arguments[^1];
        switch (option.ToLowerInvariant())
        {
            case "-view" or "-stretch": return $"unrecognized option `{option}'";
            case "-cache": return first.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || StartsWithNumber(first) ? null : Invalid(first);
            case "-affine": return null;
            case "-log": return first.Contains('%') ? null : Invalid(first);
            case "-poly": return IsNumberList(first) ? null : $"invalid list of numbers '{shown}' '{first}'";
            case "-delete": return first.StartsWith("registry:", StringComparison.OrdinalIgnoreCase) || PathParts.IsSceneList(first) ? null : $"invalid argument for option `{option}'";
            case "-clone": return PathParts.IsSceneList(first) ? null : $"invalid argument for option `{option}'";
            case "-shade": return (Geometry.Parse(first, out _) & GeometryFlags.Sigma) != 0 ? null : Invalid(first);
        }
        if (Values.TryGetValue(option, out (string List, string Wrong) set) || option[0] == '-' && OptionNames.TryGet(option[1..], out set))
        {
            string name = option.Equals("-morphology", StringComparison.OrdinalIgnoreCase) ? first.Split(':', ',')[0].Trim() : first;
            if (!OptionNames.Names(set.List, name)) return $"{set.Wrong} '{shown}' '{first}'";
        }
        switch (option.ToLowerInvariant())
        {
            case "-evaluate" or "-statistic": return Geometry.Parse(last, out _) == 0 ? Invalid(last) : null;
            case "-function": return IsNumberList(last) ? null : $"invalid list of numbers '{shown}' '{last}'";
            case "-distort" or "+distort" when first.Equals("resize", StringComparison.OrdinalIgnoreCase): return Geometry.Parse(last, out _) == 0 ? $"InvalidGeometry '{shown}' '{last}'" : null;
            case "-distort" or "+distort": return IsNumberList(last) ? null : $"invalid list of numbers '{shown}' '{last}'";
            case "-copy" when Geometry.Parse(first, out _) != 0: return Geometry.Parse(last, out _) == 0 ? Invalid(last) : null;
        }
        if (Numbers.Contains(option)) return Geometry.Parse(first, out _) == 0 ? Invalid(first) : null;
        return OptionNames.CheckNumber("magick", option, first);

        string Invalid(string value) => $"invalid argument for option '{shown}' '{value}'";
    }

    private static bool StartsWithNumber(string text)
    {
        int p = 0;
        Geometry.ReadDouble(text.AsSpan().TrimStart(), ref p);
        return p > 0;
    }

    /// <summary>StringToArrayOfDoubles(): numbers with blanks or a comma between them.</summary>
    private static bool IsNumberList(string text) => OptionParser.TryNumbers(text, out _);
}
