namespace MagickSharp;

/// <summary>Parses setting options ("-fuzz 5%", "+channel", "-define a=b") into <see cref="MagickSettings"/>.</summary>
internal static class SettingParser
{
    /// <summary>Settings with one argument that are only stored by name in <see cref="MagickSettings.Options"/>.</summary>
    private static readonly HashSet<string> Stored = new(StringComparer.OrdinalIgnoreCase)
    {
        "font", "family", "style", "weight", "stretch", "pointsize", "strokewidth", "linewidth", "kerning",
        "interline-spacing", "interword-spacing", "undercolor", "box", "tile-offset", "seed", "metric",
        "geometry", "bias", "blue-primary", "red-primary", "green-primary", "white-point", "intent", "orient",
        "extract", "format", "label", "caption", "comment", "scene", "treedepth", "quantize", "authenticate", "attenuate",
        "direction", "encoding", "affine", "endian", "title", "texture", "highlight-color", "lowlight-color",
        "masklight-color", "dissimilarity-threshold", "similarity-threshold", "preview", "limit", "cache", "debug", "display", "duration",
        "illuminant", "log",
        "precision", "word-break",
    };

    /// <summary>Settings with one argument that <see cref="Apply"/> interprets.</summary>
    private static readonly HashSet<string> Interpreted = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "bordercolor", "mattecolor", "alpha-color", "transparent-color", "fill", "stroke", "channel",
        "fuzz", "filter", "interpolate", "virtual-pixel", "intensity", "gravity", "compose", "size", "depth",
        "quality", "density", "units", "interlace", "compress", "sampling-factor", "delay", "dispose", "loop", "page",
        "type", "dither", "define", "tile",
    };

    /// <summary>What "+NAME" sets. The other options are removed by it.</summary>
    private static readonly Dictionary<string, string> PlusValues = new()
    {
        ["blue-primary"] = "0.0", ["green-primary"] = "0.0", ["red-primary"] = "0.0", ["white-point"] = "0.0", ["attenuate"] = "1.0",
        ["delay"] = "0", ["direction"] = "undefined", ["dispose"] = "undefined", ["dither"] = "none", ["encoding"] = "undefined",
        ["endian"] = "undefined", ["fill"] = "none", ["filter"] = "undefined", ["fuzz"] = "0", ["gravity"] = "none",
        ["intensity"] = "undefined", ["intent"] = "undefined", ["interlace"] = "undefined", ["interpolate"] = "undefined",
        ["loop"] = "0", ["precision"] = "-1", ["quality"] = "0", ["quantize"] = "undefined", ["stretch"] = "undefined",
        ["stroke"] = "none", ["style"] = "undefined", ["tile-offset"] = "0",
    };

    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
        { "antialias", "adjoin", "taint", "verbose", "quiet", "regard-warnings", "respect-parenthesis", "respect-parentheses", "noop", "synchronize", "ping", "concurrent", "monitor", "render",
          "black-point-compensation" };

    /// <summary>
    /// -fill and -stroke take a colour or else an image to tile, which leaves the colour as it was. The plus form means
    /// "none". Image names are stored as "fill-pattern" and "stroke-pattern"; -tile also sets the former.
    /// </summary>
    private static PixelColor? Paint(MagickSettings s, string name, string value, PixelColor? current)
    {
        s.Options.Remove(name + "-pattern");
        if (ColorParser.TryParse(value, out PixelColor color)) return color;
        if (!File.Exists(value))
            throw new MagickException(Coders.ImageFile.Find(Path.GetExtension(value).TrimStart('.')) is null
                ? $"no decode delegate for this image format `{value}'" : $"unable to open image '{value}': No such file or directory");
        SetPattern(s, name + "-pattern", value);
        return current;
    }

    /// <summary>The -tile-offset in force now belongs to the pattern; a later one does not move it.</summary>
    private static void SetPattern(MagickSettings s, string key, string file)
    {
        s.Options[key] = file;
        s.Options[key + "-offset"] = s.Option("tile-offset") ?? "0";
    }

    /// <summary>How many arguments an option takes that is not an operator.</summary>
    internal static int CountArguments(string option)
        => Flags.Contains(option[1..]) || option[0] == '+' && !option.Equals("+define", StringComparison.OrdinalIgnoreCase) ? 0
            : option.Equals("-limit", StringComparison.OrdinalIgnoreCase) ? 2 : 1;

    internal static bool IsKnown(string option)
    {
        string name = option[1..];
        return Flags.Contains(name) || Stored.Contains(name) || Interpreted.Contains(name);
    }

    /// <summary>Returns the number of arguments consumed, or -1 when the option is unknown.</summary>
    internal static int Apply(MagickSettings s, string option, ReadOnlySpan<string> rest)
    {
        bool plus = option[0] == '+';
        string name = option[1..].ToLowerInvariant();
        if (!IsKnown(option)) return -1;
        if (Flags.Contains(name)) { s.Options[name] = plus ? "false" : "true"; return 0; }
        if (plus && name == "define")
        {
            s.Options.Remove(Argument(rest, option));
            return 1;
        }
        if (!plus && name is "limit" or "debug" or "log" or "cache")
        {
            // Nothing here has these limits, and there is no log.
            int count = CountArguments(option);
            if (rest.Length >= count && name is "limit" or "debug") OptionNames.Check(option, rest[0]);
            return count;
        }
        string v = plus ? "" : Argument(rest, option);
        // Text escapes see every setting as an option of the same name.
        if (name is not ("define" or "page"))
        {
            // The original knows -bias by its newer name only.
            string key = name == "bias" ? "convolve:bias" : name;
            if (!plus) s.Options[key] = v;
            else if (PlusValues.TryGetValue(name, out string? none)) s.Options[name] = none;
            else s.Options.Remove(key);
        }
        switch (name)
        {
            case "background": s.Background = plus ? null : ColorParser.Parse(v); break;
            case "bordercolor": s.BorderColor = plus ? null : ColorParser.Parse(v); break;
            case "mattecolor" or "alpha-color": s.MatteColor = plus ? null : ColorParser.Parse(v); break;
            case "transparent-color": s.TransparentColor = plus ? null : ColorParser.Parse(v); break;
            case "fill": s.Fill = Paint(s, name, plus ? "none" : v, s.Fill); break;
            case "stroke": s.Stroke = Paint(s, name, plus ? "none" : v, s.Stroke); break;
            case "channel": s.ChannelMask = plus ? ChannelMask.Default : OptionParser.Channels(v); break;
            case "fuzz": s.Fuzz = plus ? 0 : OptionParser.NumberOrPercent(v, Quantum.Range + 1.0); break;
            case "filter": s.Filter = plus ? FilterType.Undefined : OptionParser.Enum<FilterType>(v); break;
            case "interpolate": s.Interpolate = plus ? InterpolateMethod.Undefined : OptionParser.Enum<InterpolateMethod>(v); break;
            case "virtual-pixel": s.VirtualPixel = plus ? null : OptionParser.Enum<VirtualPixelMethod>(v); break;
            case "intensity": s.Intensity = plus ? PixelIntensity.Undefined : OptionParser.Enum<PixelIntensity>(v); break;
            case "gravity": s.Gravity = plus ? Gravity.Undefined : OptionParser.Enum<Gravity>(v); break;
            case "compose": s.Compose = plus ? null : v; break;
            case "size": s.Size = plus ? null : v; break;
            case "depth": s.Depth = plus ? null : OptionParser.Integer(v); break;
            case "quality": s.Quality = plus ? 0 : OptionParser.Integer(v); break;
            case "density": s.Density = plus ? null : v; break;
            case "units": s.Units = plus ? null : OptionParser.Enum<ResolutionUnits>(v); break;
            case "interlace": s.Interlace = plus ? Interlace.Undefined : OptionParser.Enum<Interlace>(v); break;
            case "compress": s.Compression = plus ? null : v; break;
            case "sampling-factor": s.SamplingFactor = plus ? null : v; break;
            case "delay": s.Delay = plus ? "0" : v; break;
            case "dispose": s.Dispose = plus ? DisposeMethod.Undefined : OptionParser.Enum<DisposeMethod>(v); break;
            case "loop": s.Loop = plus ? 0 : OptionParser.Integer(v); break;
            case "page":
                if (plus)
                {
                    s.Page = s.PendingPage = null;
                    break;
                }
                Rect page = default;
                PageGeometry.Apply(s.PendingPage ?? "", ref page);
                GeometryFlags given = PageGeometry.Apply(v, ref page);
                s.Page = s.PendingPage = (given & (GeometryFlags.X | GeometryFlags.Y)) == 0 ? $"{page.Width}x{page.Height}"
                    : $"{page.Width}x{page.Height}{CFormat.Signed(page.X)}{CFormat.Signed(page.Y)}";
                break;
            case "type": s.Type = plus ? null : v; break;
            case "dither": s.Dither = v; break;
            case "precision": s.Session.SetPrecision(plus ? -1 : OptionParser.Integer(v)); break;
            case "define":
            {
                int eq = v.IndexOf('=');
                if (eq < 0) s.Options[v] = "";
                else s.Options[v[..eq]] = v[(eq + 1)..];
                break;
            }
            case "tile":
                // Also montage's grid ("4x3"), which is not a file name.
                s.Options.Remove("fill-pattern");
                if (plus) s.Options.Remove(name);
                else
                {
                    s.Options[name] = v;
                    if (File.Exists(v) || Geometry.Parse(v, out _) == 0) SetPattern(s, "fill-pattern", v);
                }
                break;
        }
        return plus ? 0 : 1;
    }

    private static string Argument(ReadOnlySpan<string> rest, string option)
        => rest.Length > 0 ? rest[0] : throw new UsageException($"MissingArgument `{option}'");
}
