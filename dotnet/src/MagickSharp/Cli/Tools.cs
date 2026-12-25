using System.Globalization;
using System.Text;
using MagickSharp.Coders;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>
/// How the older programs read their command line (mogrify-private.h). They collect options and apply them late
/// (FireImageStack()): all settings first, then the operators on each image. Reading another file may leave the options in
/// place, so that they act on the earlier images again later.
/// </summary>
internal sealed class ToolLine(CommandLine line)
{
    private readonly List<string> _waiting = [];
    private bool _pending;
    private int _depth;

    /// <summary>Whether reading a file ends the options before it.</summary>
    public bool Advances { get; init; }
    /// <summary>Options that this program knows; null for all.</summary>
    public HashSet<string>? Known { get; init; }
    /// <summary>Numbers of arguments that differ from those of the "magick" program.</summary>
    public Dictionary<string, int>? Counts { get; init; }
    /// <summary>Sees an option first. False: the option is not kept for the images.</summary>
    public Func<string, string?, bool>? Option { get; init; }
    /// <summary>Takes over a file name.</summary>
    public Action<string>? File { get; init; }
    /// <summary>The output, for messages.</summary>
    public string? Target { get; init; }
    /// <summary>Set after an error that does not end the program.</summary>
    public bool Failed => line.Context.Settings.Session.HasError;

    public List<Image> Images => line.Context.Images;

    public void Process(ReadOnlySpan<string> arguments)
    {
        for (int i = 0; i < arguments.Length;)
        {
            string token = arguments[i++];
            if (token == "(")
            {
                Fire(advance: true, _pending);
                line.Run([token]);
                _depth++;
            }
            else if (token.Equals("+clone", StringComparison.OrdinalIgnoreCase) || token.Equals("-clone", StringComparison.OrdinalIgnoreCase))
            {
                Fire(advance: true);
                line.Run(token[0] == '+' ? [token] : [token, i < arguments.Length ? arguments[i++] : throw new MagickException($"missing required argument `{token}'")]);
            }
            else if (token == ")")
            {
                Fire(advance: true);
                if (_depth-- == 0) throw new MagickException("unable to parse expression `)'");
                line.Run([token]);
            }
            else if (!CommandLine.IsOption(token))
            {
                if (token == "--" && i < arguments.Length) token = arguments[i++];
                Fire(Advances, _pending, lastFirst: !Advances);
                if (_waiting.Count > 0) _waiting.Add(token);
                if (File is not null) File(token);
                else if (Read(token) is { } images) Images.AddRange(images);
            }
            else
            {
                int count = Counts?.GetValueOrDefault(token[1..], -1) is >= 0 and int own ? own : CommandLine.CountArguments(token);
                if (token[1..].ToLowerInvariant() is "help" or "version" || token.Equals("-list", StringComparison.OrdinalIgnoreCase))
                {
                    line.Answer(token, i < arguments.Length ? arguments[i] : token[1] is not ('l' or 'L') ? null
                        : Target is not null ? Target : throw new MagickException($"missing required argument `{token}'"));
                    continue;
                }
                if (count < 0 || Known is not null && !Known.Contains(token[1..])) throw new MagickException($"unrecognized option `{token}'");
                if (count > arguments.Length - i) throw new MagickException($"missing required argument `{token}'");
                OptionNames.Check(line.Name, token, count > 0 ? arguments[i] : null);
                _pending = Images.Count > 0;
                // An option for the tool itself is still skipped with as many arguments as it has in the "magick" program, so
                // "-tile -size 9x7" and "-distort 3x4 -size 9x7" lose the size.
                _waiting.Add(Option is null || Option(token, count > 0 ? arguments[i] : null) ? token
                    : token[0] == '+' ? CommandLine.Skip[0] : CommandLine.Skip[Math.Max(CommandLine.CountArguments(token), 0)]);
                _waiting.AddRange(arguments.Slice(i, count));
                i += count;
                if (ActsAtOnce.Contains(token)) Fire(advance: true);
            }
        }
        if (_depth != 0) throw new MagickException($"unbalanced parenthesis `{Target ?? arguments[^1]}'");
    }

    /// <summary>Reads a file; one that fails is reported, and the program goes on without it, and without any later one.</summary>
    public List<Image>? Read(string file)
    {
        if (Failed && File is null) return null;
        try { return ImageFile.ReadFile(file, line.Context.Settings); }
        catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException)
        {
            Fail(e.Message);
            return null;
        }
    }

    public void Fail(string message)
    {
        line.Context.Settings.Session.Error(message);
    }

    /// <summary>Applies what is waiting. Without an image that is only the settings, and everything waits on.</summary>
    public void Fire(bool advance, bool fire = true, bool lastFirst = false)
    {
        if (_waiting.Count == 0 || !fire && Images.Count > 0) return;
        if (Images.Count == 0)
        {
            line.ApplySettings(_waiting);
            return;
        }
        // MogrifyImages(): the operators on lists of images come after all others, or before them.
        MagickSettings? before = lastFirst ? null : line.Context.Settings.Clone();
        line.Run(Select(lastFirst));
        // Settings take effect from their place in the line on, for the operators of either kind.
        if (before is not null && Select(true) is { Length: > 0 } lists)
        {
            line.Context.Settings = before;
            line.Run(lists);
        }
        else if (before is null) line.Run(Select(false));
        _pending = false;
        if (advance) _waiting.Clear();
    }

    /// <summary>The waiting operators that work on lists, or the others, with the settings.</summary>
    private string[] Select(bool lists)
    {
        List<string> result = [];
        for (int i = 0; i < _waiting.Count;)
        {
            string option = _waiting[i];
            int count = CommandLine.IsOption(option) ? CommandLine.CountArguments(option) + 1 : 1;
            if (i + count > _waiting.Count) break;
            if (CommandLine.IsOption(option) && !CommandLine.Skip.Contains(option)
                && (ListOperators.Contains(option[1..]) == lists || SettingParser.IsKnown(option))) result.AddRange(_waiting.GetRange(i, count));
            i += count;
        }
        return [.. result];
    }

    /// <summary>What MogrifyImageList() handles.</summary>
    private static readonly HashSet<string> ListOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "affinity", "append", "average", "channel-fx", "clut", "coalesce", "combine", "compare", "complex", "composite",
        "copy", "deconstruct", "delete", "dither", "duplicate", "evaluate-sequence", "fft", "flatten", "fx", "hald-clut",
        "ift", "insert", "interpolate", "layers", "map", "maximum", "minimum", "morph", "mosaic", "poly", "print", "process",
        "reverse", "shuffle", "smush", "swap", "write",
    };

    /// <summary>FinalizeImageSettings()</summary>
    public void Finish(bool advance = true)
    {
        Fire(advance);
        line.Synchronize();
    }

    /// <summary>FireOptionFlag</summary>
    private static readonly HashSet<string> ActsAtOnce = new(StringComparer.OrdinalIgnoreCase)
    {
        "-quiet", "+quiet", "-append", "+append", "-average", "-channel-fx", "-clut", "-coalesce", "-combine", "+combine", "-compare",
        "-complex", "-composite", "-copy", "-crop", "+debug", "-debug", "-deconstruct", "-define", "+define", "+delete", "-delete",
        "+duplicate", "-duplicate", "-evaluate-sequence", "+features", "-features", "-fft", "+fft", "-flatten", "+fx", "-fx",
        "-hald-clut", "-identify", "-ift", "+ift", "+insert", "-insert", "-layers", "-limit", "+map", "-median", "-metric", "-moments",
        "+moments", "-morph", "-mosaic", "-poly", "-print", "-process", "+remap", "-reverse", "-separate", "-shuffle", "-smush",
        "+smush", "+swap", "-swap", "-write", "+write", "+clone", "-clone",
    };
}

/// <summary>The programs "convert", "mogrify", "composite" and "compare", run as "magick NAME ...". Each returns the exit code.</summary>
internal static class Tools
{
    public static int Convert(CommandLine line, ReadOnlySpan<string> arguments)
    {
        ToolLine tool = new(line) { Advances = true, Target = arguments[^1] };
        line.Context.Settings.KeepsFileMode = true;
        tool.Process(arguments[..^1]);
        tool.Finish();
        string target = arguments[^1];
        if (tool.Images.Count == 0) throw new MagickException($"no images defined `{target}'");
        if (CommandLine.IsOption(target)) throw new MagickException($"missing an image filename `{target}'");
        ImageFile.WriteFile(tool.Images, target, line.Context.Settings);
        bool failed = tool.Failed;
        line.Report(stop: false, last: true);
        return failed ? 1 : 0;
    }

    /// <summary>Changes files in place, or with -path or -format writes them elsewhere.</summary>
    public static int Mogrify(CommandLine line, ReadOnlySpan<string> arguments)
    {
        string? format = null, path = null;
        bool common = false;
        ToolLine? tool = null;
        tool = new(line)
        {
            Option = (option, value) =>
            {
                switch (option.ToLowerInvariant())
                {
                    case "-format" or "+format":
                        format = value;
                        if (format is not null && !ImageFile.Knows(format)) throw new MagickException($"unrecognized image format `{format}'");
                        return false;
                    case "-path" or "+path":
                        path = value;
                        return false;
                    case "+map": common = true; break;
                    case "-map": common = false; break;
                }
                return true;
            },
            File = Change,
        };
        tool.Process(arguments);
        bool failed = tool.Failed;
        line.Report(stop: false, last: true);
        return failed ? 1 : 0;

        void Change(string file)
        {
            MagickSettings settings = line.Context.Settings;
            if (tool!.Read(file) is not { } images) return;
            try
            {
                string target = images[0].Attributes.FileName;
                if (format is not null) target = WithoutExtension(images[0].Attributes.SourceName);
                if (path is not null) target = path + "/" + Path.GetFileName(new PathParts(file).Canonical);
                if (format is not null) target = WithFormat(target, format);
                DateTime written = System.IO.File.Exists(file) ? System.IO.File.GetLastWriteTimeUtc(file) : default;
                line.Context.Images = images;
                tool.Finish(advance: false);
                images = line.Context.Images;
                if (images.Count == 0) return;
                if (common) Quantization.Quantize(images, BuiltinOperators.GetQuantizeSettings(settings));
                string prefix = new PathParts(file).Magick;
                string kind = format ?? (prefix.Length > 0 ? prefix : images[0].Attributes.FormatName);
                ImageFile.WriteFile(images, $"{kind}:{target}", settings);
                if (written != default && settings.Option("preserve-timestamp") is "true" && System.IO.File.Exists(target)) System.IO.File.SetLastWriteTimeUtc(target, written);
            }
            catch (Exception e) when (e is MagickException or IOException or UnauthorizedAccessException) { tool.Fail(e.Message); }
            finally
            {
                foreach (Image image in line.Context.Images.Union(images)) image.Dispose();
                line.Context.Images = [];
            }
        }
    }

    /// <summary>GetPathComponent(BasePathSansCompressExtension)</summary>
    private static string WithoutExtension(string path)
    {
        string name = Path.GetFileName(path);
        return Path.GetExtension(name).ToLowerInvariant() is ".z" or ".gz" or ".bz2" or ".wmz" or ".svgz" ? Path.ChangeExtension(path, null) : path;
    }

    /// <summary>AppendImageFormat(): exchanges the extension.</summary>
    private static string WithFormat(string path, string format)
    {
        if (path is "-") return $"{format}:{path}";
        if (Path.GetExtension(path).ToLowerInvariant() is ".z" or ".gz" or ".bz2" or ".wmz" or ".svgz") path = path[..^Path.GetExtension(path).Length];
        return path[..^Path.GetExtension(path).Length] + "." + format;
    }

    public static int Composite(CommandLine line, ReadOnlySpan<string> arguments)
    {
        ComposeOperator compose = ComposeOperator.Over;
        string? values = null, geometry = null, watermark = null;
        Gravity gravity = Gravity.Undefined;
        (int X, int Y)? stereo = null;
        ChannelMask? mask = null;
        bool tile = false, distorts = false;
        ToolLine tool = new(line)
        {
            Known = CompositeOptions,
            Counts = new(StringComparer.OrdinalIgnoreCase) { ["tile"] = 0, ["distort"] = 1 },
            Target = arguments[^1],
            Option = (option, value) =>
            {
                string name = option[1..].ToLowerInvariant();
                switch (name)
                {
                    case "blend": return With(ComposeOperator.Blend);
                    case "displace": return With(ComposeOperator.Displace);
                    case "dissolve": return With(ComposeOperator.Dissolve);
                    case "distort":
                        distorts = value is not null;
                        return With(ComposeOperator.Distort);
                    case "watermark": return With(ComposeOperator.Modulate);
                    case "blur":
                        With(ComposeOperator.Blur);
                        break;
                    case "compose": compose = value is null ? ComposeOperator.Over : ComposeOperators.Parse(value); break;
                    case "geometry": geometry = value; break;
                    case "gravity": gravity = value is null ? Gravity.Undefined : OptionParser.Enum<Gravity>(value); break;
                    case "channel": mask = value is null ? null : OptionParser.Channels(value); break;
                    case "stegano": watermark = value; return false;
                    case "stereo":
                        if (value is null) stereo = null;
                        else
                        {
                            Rect offset = default;
                            stereo = (Geometry.ParseRect(value, ref offset) & GeometryFlags.Y) == 0 ? (offset.X, offset.X) : (offset.X, offset.Y);
                        }
                        return false;
                    case "tile": tile = option[0] == '-'; return false;
                }
                return true;

                bool With(ComposeOperator op)
                {
                    values = value;
                    if (value is not null) compose = op;
                    return false;
                }
            },
        };
        tool.Process(arguments[..^1]);
        if (tool.Images.Count < 2) throw new MagickException($"missing an image filename `{arguments[^1]}'");
        tool.Finish();
        if (tool.Images.Count < 2) throw new MagickException($"missing an image filename `{arguments[^1]}'");

        // The original also tries this as the operator of the same name, and complains about the method.
        if (distorts) tool.Fail("invalid argument for option Unrecognized : 'Unknown Distortion Method'");
        MagickSettings settings = line.Context.Settings;
        Image source = tool.Images[0].Clone(), target = tool.Images[1].Clone();
        Image? third = tool.Images.Count > 2 ? tool.Images[2] : null;
        if (source.Attributes.Artifacts.GetValueOrDefault(BuiltinOperators.GeometryKey) is { } size) BuiltinOperators.ResizeSource(source, size, settings);
        bool clip = ComposeOperators.ClipsToSelf(compose);
        if (settings.Option("compose:clip-to-self") is { } text) clip = Compositor.IsTrue(text);
        if (settings.Option("compose:outside-overlay") is { } outside) clip = Compositor.IsFalse(outside);
        source.Attributes.ChannelMask = mask ?? ChannelMask.Default;
        if (values is not null) target.Attributes.Artifacts["compose:args"] = values;
        if (watermark is not null) Replace(TwoImageEffects.Stegano(target, source, OptionParser.Integer(watermark)));
        else if (stereo is { } shift) Replace(TwoImageEffects.Stereo(target, source, shift.X, shift.Y));
        else if (tile)
        {
            for (int y = 0; y < target.Height; y += source.Height)
                for (int x = 0; x < target.Width; x += source.Width) Compositor.Composite(target, source, compose, true, x, y);
        }
        else
        {
            Rect place = new(0, 0, target.Width, target.Height);
            Geometry.ParseRect(geometry, ref place);
            (place.Width, place.Height) = (source.Width, source.Height);
            Geometry.AdjustForGravity(target.Width, target.Height, gravity, ref place);
            target.Attributes.Gravity = gravity;
            if (third is null) Compositor.Composite(target, source, compose, clip, place.X, place.Y);
            else
            {
                Image canvas = target.Clone();
                Compositor.Composite(target, source, compose, clip, place.X, place.Y);
                Compositor.Composite(target, third, ComposeOperator.CopyAlpha, true, 0, 0);
                Compositor.Composite(canvas, target, ComposeOperator.Over, clip, 0, 0);
                Replace(canvas);
            }
        }
        source.Dispose();
        foreach (Image image in tool.Images) image.Dispose();
        line.Context.Images = [target];
        ImageFile.WriteFile([target], arguments[^1], settings);
        bool failed = tool.Failed;
        line.Report(stop: false, last: true);
        return failed ? 1 : 0;

        void Replace(Image result)
        {
            target.Dispose();
            target = result;
        }
    }

    /// <summary>Prints how much two images differ and writes an image that shows where. 0: similar, 1: dissimilar, 2: failed.</summary>
    public static int Compare(CommandLine line, ReadOnlySpan<string> arguments)
    {
        Metric metric = Metric.Undefined;
        double dissimilar = 1.0 / Math.PI, threshold = -1.0;
        bool search = false;
        string? format = null;
        ToolLine tool = new(line)
        {
            Known = CompareOptions,
            Target = arguments[^1],
            Option = (option, value) =>
            {
                switch (option[1..].ToLowerInvariant())
                {
                    case "metric":
                        if (value is not null && !OptionParser.TryEnum(value, out metric)) throw new MagickException($"unrecognized metric type `{value}'");
                        break;
                    case "dissimilarity-threshold": dissimilar = value is null ? 1.0 / Math.PI : OptionParser.Number(value); return false;
                    case "similarity-threshold": threshold = value is null ? -1.0 : OptionParser.Number(value); return false;
                    case "subimage-search": search = option[0] == '-'; return false;
                    case "format": format = value; break;
                }
                return true;
            },
        };
        tool.Process(arguments[..^1]);
        string last = arguments[^2];
        if (tool.Images.Count < 2) throw new MagickException($"missing an image filename `{last}'");
        tool.Finish();
        if (tool.Images.Count < 2) throw new MagickException($"missing an image filename `{last}'");

        MagickSettings settings = line.Context.Settings;
        Image a = tool.Images[0], b = tool.Images[1];
        foreach (string key in (ReadOnlySpan<string>)["highlight-color", "lowlight-color"])
            if (settings.Option(key) is { } color) a.Attributes.Artifacts["compare:" + key] = color;
        Rect offset = default;
        double similarity = 0, distortion;
        List<Image> result = [];
        Image? map = null;
        bool higher = metric is Metric.NCC or Metric.DPC or Metric.PHASE or Metric.SSIM;
        if (search)
        {
            map = ImageComparison.Search(a, b, metric, out offset, out similarity) ?? throw new MagickException("geometry does not contain image");
            if (metric == Metric.PSNR ? similarity < Quantum.SafeReciprocal(dissimilar) : (higher ? 1.0 - similarity : similarity) >= dissimilar)
                settings.Session.Warn($"images too dissimilar `{a.Attributes.FileName}'");
            using Image overlaid = a.Clone();
            Compositor.Composite(overlaid, b, ComposeOperator.Copy, true, offset.X, offset.Y);
            result.Add(ImageComparison.Compare(a, overlaid, metric, out distortion));
            using Image part = Cropper.Crop(a, new(offset.X, offset.Y, b.Width, b.Height));
            part.Attributes.Artifacts["compare:virtual-pixels"] = "false";
            using Image? overlap = metric == Metric.PHASH && (part.Width < b.Width || part.Height < b.Height)
                ? Cropper.Crop(b, new(0, 0, part.Width, part.Height)) : null;
            distortion = ImageComparison.GetDistortion(part, overlap ?? b, metric);
            map.Attributes.Type = ImageType.Undefined;
            map.Attributes.Depth = 32;
            result.Add(map);
        }
        else result.Add(ImageComparison.Compare(a, b, metric, out distortion));

        double scale = Quantum.Range;
        string name = metric == Metric.Undefined ? "Undefined" : metric.ToString();
        ChannelPairs pairs = new(a, b);
        switch (metric)
        {
            case Metric.AE or Metric.PDC: scale = (double)pairs.Width * pairs.Height; break;
            case Metric.DPC or Metric.PHASE or Metric.NCC: WarnIfConstant(); break;
            case Metric.PAE when search && a.Width == b.Width && a.Height == b.Height:
                settings.Session.Warn($"subimage search metric is unreliable for equal-sized images ({name})");
                break;
            case Metric.PHASH:
                scale = 1.0;
                if (!search) WarnIfConstant();
                break;
            case Metric.PSNR: scale = 10.0 * Math.Log10(1.0 / Quantum.Epsilon); break;
        }
        bool similar = metric == Metric.PSNR ? Math.Abs(distortion) >= 1.0 - 1.0e-6 : Math.Abs(distortion) <= 1.0e-6;

        string N(double v) => VerboseDescription.Number(v, settings.Precision);
        StringBuilder text = new();
        if (settings.IsVerbose) Describe();
        else
        {
            text.Append(metric == Metric.MEPP && !search ? $"{N(scale * distortion)} ({N(distortion)}, {N(ImageComparison.MeasureError(a, b).Maximum)})"
                : $"{N(scale * distortion)} ({N(distortion)})");
            if (search) text.Append(CultureInfo.InvariantCulture, $" @ {offset.X},{offset.Y} [{N(similarity)}]");
        }
        line.WriteMessage(text.ToString());
        if (metric == Metric.MEPP && !search) result[0].Attributes.QuantizeError = ImageComparison.MeasureError(a, b);
        foreach (Image image in result) image.Attributes.Page = default;
        ImageFile.WriteFile(result, arguments[^1], settings);
        if (format is not null) settings.StandardOutput.Write(Encoding.UTF8.GetBytes(PropertyText.Interpret(format, result[0], settings, result)));
        foreach (Image image in result) image.Dispose();
        bool failed = tool.Failed;
        line.Report(stop: false, last: true);
        return failed ? 2 : similar ? 0 : 1;

        void WarnIfConstant()
        {
            (float low, float high) = ChannelMeasure.Range(b, PointMap.UpdateBits(b));
            if (Math.Abs(high - low) < Quantum.Epsilon) settings.Session.Warn($"search metric is unreliable for constant-color images ({name})");
        }

        void Describe()
        {
            double[] each = ImageComparison.GetChannelDistortions(a, b, metric);
            double all = ImageComparison.GetDistortion(a, b, metric);
            text.Append($"Image: {a.Attributes.FileName}\n");
            if (a.Width != b.Width || a.Height != b.Height) text.Append($"Offset: {offset.X},{offset.Y}\n");
            text.Append($"  Channel distortion: {name}\n");
            if (metric == Metric.MEPP) text.Append($"    {N(all)} ({N(all)}, {N(ImageComparison.MeasureError(a, b).Maximum)})\n");
            else if (metric != Metric.Undefined)
            {
                bool both = metric is Metric.Fuzz or Metric.MAE or Metric.MSE or Metric.PAE or Metric.RMSE, scaled = metric is Metric.AE or Metric.PDC;
                string[] names = a.ColorChannels switch { 1 => ["gray"], 4 => ["cyan", "magenta", "yellow", "black"], _ => ["red", "green", "blue"] };
                for (int c = 0; c < names.Length; c++) Line(names[c], each[c]);
                if (a.HasAlpha) Line("alpha", each[a.AlphaIndex]);
                Line("all", all);

                void Line(string channel, double v)
                    => text.Append($"    {channel}: {N(both || scaled ? scale * v : v)}{(both ? $" ({N(v)})" : "")}\n");
            }
            if (search)
                text.Append($"   Offset: {offset.X},{offset.Y}\n   Similarity metric: {N(similarity)}\n   Similarity threshold: {N(threshold)}\n   Dissimilarity threshold: {N(dissimilar)}\n");
        }
    }

    private static readonly HashSet<string> CompositeOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "affine", "alpha", "authenticate", "background", "blend", "blue-primary", "blur", "border", "bordercolor", "cache",
        "channel", "colors", "colorspace", "comment", "compose", "compress", "concurrent", "debug", "decipher", "define",
        "density", "depth", "displace", "display", "dispose", "dissolve", "distort", "dither", "duration", "encipher",
        "encoding", "endian", "extract", "filter", "font", "format", "geometry", "gravity", "green-primary", "help",
        "identify", "interlace", "interpolate", "label", "limit", "list", "log", "matte", "monitor", "monochrome", "negate",
        "noop", "page", "pointsize", "process", "profile", "quality", "quantize", "quiet", "red-primary", "regard-warnings",
        "render", "repage", "resize", "rotate", "sampling-factor", "scene", "seed", "sharpen", "shave", "size", "stegano",
        "stereo", "strip", "support", "swap", "synchronize", "taint", "thumbnail", "tile", "transform", "transparent-color",
        "treedepth", "type", "units", "unsharp", "verbose", "version", "virtual-pixel", "watermark", "white-point", "write",
    };

    private static readonly HashSet<string> CompareOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "adjoin", "alpha", "authenticate", "auto-orient", "background", "brightness-contrast", "cache", "channel",
        "colorspace", "compose", "compress", "concurrent", "crop", "debug", "decipher", "define", "delete", "density", "depth",
        "dissimilarity-threshold", "distort", "duration", "encipher", "extract", "format", "fuzz", "gravity", "help",
        "highlight-color", "identify", "interlace", "level", "limit", "list", "log", "lowlight-color", "matte", "metric",
        "monitor", "negate", "passphrase", "precision", "profile", "quality", "quantize", "quiet", "read-mask",
        "regard-warnings", "repage", "resize", "rotate", "sampling-factor", "seed", "separate", "set", "sigmoidal-contrast",
        "similarity-threshold", "size", "subimage-search", "synchronize", "taint", "transparent-color", "trim", "type",
        "verbose", "version", "virtual-pixel", "write", "write-mask",
    };
}
