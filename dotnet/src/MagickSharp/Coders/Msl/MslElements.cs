using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Coders;

/// <summary>MSLStartElement(): what each element does. Attribute names and their quirks are those of the original.</summary>
internal sealed partial class MslInterpreter
{
    /// <summary>The attributes with percent escapes filled in from the attributes of the level, not from its image.</summary>
    private IEnumerable<(string Key, string Value, string Name)> Values(List<(string Name, string Value)> attributes)
    {
        foreach ((string name, string raw) in attributes)
        {
            string value = raw;
            Ignore(() => value = PropertyText.Interpret(raw, Top.Attributes, Settings));
            yield return (name.ToLowerInvariant(), value, name);
        }
    }

    /// <summary>An operator that makes a new image, which replaces all images of the level.</summary>
    private void Replace(string option, Action<Image> run, ChannelMask? channel = null) => Operate(option, run, channel, replaces: true);

    /// <summary>An operator that changes the first image of the level.</summary>
    private void Change(string option, Action<Image> run, ChannelMask? channel = null) => Operate(option, run, channel, replaces: false);

    private void Operate(string option, Action<Image> run, ChannelMask? channel, bool replaces) => Report(() =>
    {
        Image image = Image;
        ChannelMask before = image.Attributes.ChannelMask;
        PipelineContext context = new() { Images = [image], Settings = Settings };
        if (channel is { } mask) image.Attributes.ChannelMask = mask;
        bool done = false;
        try
        {
            OperatorTable.RunAs(option, context, run);
            done = true;
        }
        finally
        {
            // A new image keeps the channels that it was made with.
            if (!done || !replaces) image.Attributes.ChannelMask = before;
        }
        if (replaces) KeepFirst();
    });

    private void KeepFirst()
    {
        foreach (Image other in Top.Images.Skip(1)) other.Dispose();
        Top.Images.RemoveRange(1, Top.Images.Count - 1);
    }

    /// <summary>An operator of the command line without arguments, on the first image or on all of them.</summary>
    private void Table(string option, bool replaces = true, bool list = false)
    {
        if (!OperatorTable.Default.TryGet(option, out OperatorTable.Entry entry)) throw new InvalidOperationException(option);
        Report(() =>
        {
            PipelineContext context = new() { Images = list ? Top.Images : [Image], Settings = Settings };
            entry.Run(context, new OperatorArguments(option, [], Settings));
            if (list) Top.Images = context.Images;
            else if (replaces) KeepFirst();
        });
    }

    /// <summary>For elements that take no attributes.</summary>
    private void NoAttributes(List<(string Name, string Value)> attributes)
    {
        foreach ((string name, _) in attributes) Unknown(name);
    }

    private void Run(string element, List<(string Name, string Value)> attributes)
    {
        string tag = element.ToLowerInvariant();
        switch (tag)
        {
            case "msl" or "comment" or "label": return;
            case "group": _groups.Add(0); return;
            case "image": Open(attributes); return;
            case "read":
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "filename") ReadGuarded(value);
                    else Set(name, value);
                return;
            case "print":
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "output") Settings.StandardOutput.Write(System.Text.Encoding.UTF8.GetBytes(value));
                    else Unknown(name);
                return;
            case "add-noise" or "annotate" or "append" or "autoorient" or "blur" or "border" or "charcoal" or "chop" or "color-floodfill"
                or "colorize" or "composite" or "contrast" or "crop" or "cycle-colormap" or "despeckle" or "display" or "draw" or "edge" or "emboss"
                or "enhance" or "equalize" or "flatten" or "flip" or "flop" or "frame" or "gamma" or "get" or "implode" or "level" or "magnify"
                or "map" or "matte-floodfill" or "median-filter" or "minify" or "modulate" or "negate" or "normalize" or "oil-paint" or "opaque"
                or "profile" or "quantize" or "query-font-metrics" or "raise" or "reduce-noise" or "repage" or "resample" or "resize" or "roll"
                or "rotate" or "threshold" or "transparent" or "trim" or "write":
                if (Ready(element)) Edit(tag, element, attributes);
                return;
            // The original has code for "set", "sample", "shave" and all other elements with an s, but no case that leads there.
            default: Error("unrecognized element", element); return;
        }
    }

    private void Open(List<(string Name, string Value)> attributes)
    {
        Level outer = Top;
        Image properties = outer.Attributes.Clone();
        _levels.Add(new(outer.Settings.Clone(), outer.Draw.Clone(), properties));
        if (_groups.Count > 0) _groups[^1]++;
        foreach ((string key, string value, string name) in Values(attributes))
            if (key == "color") Read("xc:" + value);
            else Set(name, value);
    }

    private void ReadGuarded(string file)
    {
        if (!Session.EnterScript(file))
        {
            Error("vector graphics nested too deeply", file);
            return;
        }
        try { Read(file); }
        finally { Session.LeaveScript(file); }
    }

    private void Edit(string tag, string element, List<(string Name, string Value)> attributes)
    {
        ImageAttributes a = Image.Attributes;
        switch (tag)
        {
            case "append":
            {
                bool stack = false;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "stack") Assign(value, ref stack, "UnrecognizedBooleanType");
                    else Unknown(name);
                Table(stack ? "-append" : "+append", list: true);
                break;
            }
            case "autoorient": Table("-auto-orient"); break;
            case "flatten": Table("-flatten", list: true); break;
            case "trim": Replace("-crop", static i => Transform.Crop(i, default)); break;
            case "despeckle" or "enhance" or "flip" or "flop" or "magnify":
                NoAttributes(attributes);
                Table("-" + tag);
                break;
            case "minify":
                NoAttributes(attributes);
                Replace("-resize", static i => Resize.Apply(i, Math.Max(i.Width / 2, 1), Math.Max(i.Height / 2, 1), FilterType.Spline));
                break;
            case "equalize":
                NoAttributes(attributes);
                Table("-" + tag, replaces: false);
                break;
            case "display":
                NoAttributes(attributes);
                Error("unable to open X server", Environment.GetEnvironmentVariable("DISPLAY") ?? "");
                break;
            case "add-noise":
            {
                NoiseType noise = NoiseType.Uniform;
                ChannelMask channel = ChannelMask.Default;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "channel") AssignChannel(value, ref channel);
                    else if (key == "noise") Assign(value, ref noise, "UnrecognizedNoiseType");
                    else Unknown(name);
                Replace("+noise", i => Visual.AddNoise(i, noise, 1.0, Settings), channel);
                break;
            }
            case "border": case "frame": case "raise": Decorate(tag, attributes); break;
            case "chop": case "crop": case "roll": case "repage": Cut(tag, attributes); break;
            case "resize": case "resample": Scale(tag, attributes); break;
            case "color-floodfill": case "matte-floodfill": Flood(tag, attributes); break;
            case "colorize":
            {
                string blend = "100";
                PixelColor target = new(0, 0, 0);
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "blend") blend = value;
                    else if (key == "fill") Report(() => target = ColorParser.Parse(value));
                    else Unknown(name);
                Replace("-colorize", i => Visual.Colorize(i, blend, target));
                break;
            }
            case "composite": Compose(attributes); break;
            case "contrast":
            {
                bool sharpen = false;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "sharpen") Assign(value, ref sharpen, "UnrecognizedBooleanType");
                    else Unknown(name);
                Table(sharpen ? "-contrast" : "+contrast", replaces: false);
                break;
            }
            case "cycle-colormap":
            {
                int display = 0;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "display") display = Whole(value);
                    else Unknown(name);
                Ignore(() => EnhanceFilter.CycleColormap(Image, display, Settings));
                break;
            }
            case "annotate" or "draw" or "query-font-metrics": Text(tag, attributes); break;
            case "gamma":
            {
                double[] parts = [0, 0, 0];
                string gamma = "";
                foreach ((string key, string value, string name) in Values(attributes))
                    switch (key)
                    {
                        case "red": parts[0] = Number(value); break;
                        case "green": parts[1] = Number(value); break;
                        case "blue": parts[2] = Number(value); break;
                        case "gamma": gamma = value; break;
                        // Checked, but without any effect.
                        case "channel": Parse(value, out ChannelMask _); break;
                        default: Unknown(name); break;
                    }
                // Only the first of three numbers is ever used.
                double exponent = gamma.Length > 0 ? Number(gamma) : Number(MvgReader.FormatG(parts[0]));
                Change("-gamma-map", i => Enhancement.GammaMap(i, exponent));
                break;
            }
            case "get":
                foreach ((string name, string key) in attributes)
                    if (name.ToLowerInvariant() is ("width" or "height") and string side)
                        Report(() => ImageProperties.Set(Top.Attributes, key, side == "width" ? $"{Image.Width}" : $"{Image.Height}", _session));
                    else Unknown(name);
                break;
            case "level":
            {
                (double black, double gamma, double white) = (0, 1, Quantum.Range);
                foreach ((string name, string value) in attributes)
                    switch (name.ToLowerInvariant())
                    {
                        case "black": black = Number(value); break;
                        case "gamma": gamma = Number(value); break;
                        case "white": white = Number(value); break;
                        default: Unknown(name); break;
                    }
                Change("-level", i => Enhancement.Level(i, black, white, gamma));
                break;
            }
            case "map":
            {
                bool dither = false;
                Image? map = null;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "dither") Assign(value, ref dither, "UnrecognizedBooleanType");
                    else if (key == "image") map = Find(value) ?? map;
                    else Unknown(name);
                if (map is not null) Ignore(() => Quantization.Remap(Image, map, new(Dither: dither ? DitherMethod.Riemersma : DitherMethod.None)));
                break;
            }
            case "modulate":
            {
                (double brightness, double saturation, double hue) = (100, 100, 100);
                foreach ((string key, string value, string name) in Values(attributes))
                    switch (key)
                    {
                        case "blackness" or "brightness" or "lightness": brightness = Number(value); break;
                        case "saturation" or "whiteness": saturation = Number(value); break;
                        case "hue": hue = Number(value); break;
                        case "factor":
                            Geometry.Parse(value, out GeometryInfo g);
                            (brightness, saturation, hue) = (g.Rho, g.Sigma, g.Xi);
                            break;
                        default: Unknown(name); break;
                    }
                string text = $"{MvgReader.FormatG(brightness)},{MvgReader.FormatG(saturation)},{MvgReader.FormatG(hue)}";
                Change("-modulate", i => ColorOperations.Modulate(i, text));
                break;
            }
            case "negate" or "normalize":
            {
                bool gray = false;
                ChannelMask channel = ChannelMask.Default;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "channel") AssignChannel(value, ref channel);
                    else if (key == "gray" && tag == "negate") Assign(value, ref gray, "UnrecognizedBooleanType");
                    else Unknown(name);
                if (tag == "normalize") Table("-normalize", replaces: false);
                else Change("-negate", i => ColorOperations.Negate(i, gray), channel);
                break;
            }
            case "opaque":
            {
                PixelColor none = ColorParser.Parse("none"), fill = none;
                ChannelMask channel = ChannelMask.Default;
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key == "channel") AssignChannel(value, ref channel);
                    else if (key == "fill") Ignore(() => fill = ColorParser.Parse(value));
                    else if (key == "fuzz") a.Fuzz = Number(value);
                    else Unknown(name);
                Change("-opaque", i => Painter.Opaque(i, none, fill, invert: false), channel);
                break;
            }
            case "profile":
                foreach ((string name, _) in attributes)
                    Ignore(() =>
                    {
                        foreach ((string key, byte[] data) in ColorProfiles.Load(name, Settings)) ColorProfiles.Apply(Image, key, data);
                    });
                break;
            case "quantize":
            {
                QuantizeSettings quantize = new(256, 0, DitherMethod.Riemersma);
                foreach ((string key, string value, string name) in Values(attributes))
                    switch (key)
                    {
                        case "colors": quantize = quantize with { Colors = Whole(value) }; break;
                        case "treedepth": quantize = quantize with { TreeDepth = Whole(value) }; break;
                        case "colorspace":
                            if (Parse(value, out Colorspace space, "UnrecognizedColorspaceType")) quantize = quantize with { Colorspace = space };
                            break;
                        case "dither":
                            if (Parse(value, out DitherMethod dither, "UnrecognizedBooleanType")) quantize = quantize with { Dither = dither };
                            break;
                        case "measure":
                            if (Parse(value, out bool measure, "UnrecognizedBooleanType")) quantize = quantize with { MeasureError = measure };
                            break;
                        default: Unknown(name); break;
                    }
                Ignore(() => Quantization.Quantize(Image, quantize));
                break;
            }
            case "transparent":
                foreach ((string key, string value, string name) in Values(attributes))
                    if (key != "color") Unknown(name);
                    else
                    {
                        PixelColor color = new(0, 0, 0);
                        Ignore(() => color = ColorParser.Parse(value));
                        Change("-transparent", i => Painter.Transparent(i, color, 0, invert: false));
                    }
                break;
            case "write": Write(attributes); break;
            default: Filter(tag, attributes); break;
        }
    }

    private void Assign<T>(string text, ref T target, string reason) where T : struct, Enum
    {
        if (Parse(text, out T value, reason)) target = value;
    }

    private void Assign(string text, ref bool target, string reason)
    {
        if (Parse(text, out bool value, reason)) target = value;
    }

    private void AssignChannel(string text, ref ChannelMask target)
    {
        if (Parse(text, out ChannelMask value)) target = value;
    }

    /// <summary>ParseGeometry() into two numbers, where the second has a value of its own when it is missing.</summary>
    private static void Pair(string text, ref double first, ref double second, double missing = 1.0)
    {
        GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
        if ((f & GeometryFlags.Rho) != 0) first = g.Rho;
        second = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : missing;
    }

    /// <summary>Filters with one or two numbers. Some of the original's attributes only take whole numbers.</summary>
    private void Filter(string tag, List<(string Name, string Value)> attributes)
    {
        double first = 0.0, second = tag == "charcoal" ? 1.0 : 0.0;
        (string one, string? two, bool geometry) = tag switch
        {
            "blur" or "emboss" => ("radius", "sigma", true),
            "charcoal" => ("radius", "sigma", false),
            "edge" or "median-filter" or "oil-paint" or "reduce-noise" => ("radius", null, true),
            "implode" => ("amount", null, true),
            "rotate" => ("degrees", null, true),
            _ => ("threshold", (string?)null, false),
        };
        ChannelMask channel = ChannelMask.Default;
        if (tag == "threshold" && attributes.Count == 0) return;
        foreach ((string key, string value, string name) in Values(attributes))
        {
            if (key == one) first = Number(value);
            else if (key == two) second = Whole(value);
            else if (key == "geometry" && geometry)
                Pair(value, ref first, ref second);
            else if (key == "channel" && tag == "blur") AssignChannel(value, ref channel);
            else Unknown(name);
        }
        switch (tag)
        {
            case "blur": Replace("-blur", i => Effect.Blur(i, first, second), channel); break;
            case "charcoal": Replace("-charcoal", i => Visual.Charcoal(i, first, second)); break;
            case "edge": Replace("-edge", i => Effect.Edge(i, first)); break;
            case "emboss": Replace("-emboss", i => Effect.Emboss(i, first, second)); break;
            case "implode": Replace("-implode", i => Warp.Implode(i, first)); break;
            case "median-filter": Replace("-statistic", i => Statistic.Apply(i, StatisticType.Median, Size(first), Size(second))); break;
            case "reduce-noise": Replace("-statistic", i => Statistic.Apply(i, StatisticType.NonPeak, Size(first), Size(second))); break;
            case "oil-paint": Replace("-paint", i => i.ReplacePixels(Painter.Oil(i, first, second))); break;
            case "rotate": Replace("-rotate", i => Shear.Rotate(i, first)); break;
            case "threshold": Change("-threshold", i => Thresholds.Bilevel(i, first)); break;
        }

        static int Size(double v) => v is >= 0 and < int.MaxValue ? (int)v : throw new MagickException("memory allocation failed");
    }

    /// <summary>A size and position given by the attribute geometry, or by width, height, x and y.</summary>
    private bool Place(string key, string value, ref Rect r, string allowed)
    {
        if (!allowed.Contains($"{key} ")) return false;
        switch (key)
        {
            case "geometry":
                GeometryFlags flags = GeometryFlags.None;
                Rect given = r;
                // A wrong one is not reported. What is there without a geometry is used then.
                Ignore(() => flags = allowed.StartsWith("gravity", StringComparison.Ordinal) ? ImageGeometry.ParseGravity(Image, value, out given)
                    : allowed.StartsWith("region", StringComparison.Ordinal) ? ImageGeometry.ParseRegion(Image, value, out given)
                    : ImageGeometry.ParsePage(Image, value, out given));
                r = given;
                if (allowed.StartsWith("geometry", StringComparison.Ordinal) && (flags & GeometryFlags.Height) == 0) r.Height = r.Width;
                break;
            case "width": r.Width = Whole(value); break;
            case "height": r.Height = Whole(value); break;
            case "x": r.X = Whole(value); break;
            case "y": r.Y = Whole(value); break;
        }
        return true;
    }

    private void Decorate(string tag, List<(string Name, string Value)> attributes)
    {
        ImageAttributes a = Image.Attributes;
        Rect size = tag == "frame" ? default : new(0, 0, Image.Width, Image.Height);
        bool raise = false;
        foreach ((string key, string value, string name) in Values(attributes))
        {
            if (Place(key, value, ref size, "geometry width height ")) continue;
            switch (key)
            {
                case "compose" when tag != "raise":
                    try
                    {
                        ComposeOperators.Parse(value);
                        a.Compose = value;
                    }
                    catch (MagickException) { Error("UnrecognizedComposeType", value); }
                    break;
                case "fill" when tag == "border": Ignore(() => a.BorderColor = ColorParser.Parse(value)); break;
                case "fill" when tag == "frame": Ignore(() => a.MatteColor = ColorParser.Parse(value)); break;
                case "outer" when tag == "frame": size.X = Whole(value); break;
                case "inner" when tag == "frame": size.Y = Whole(value); break;
                case "raise" when tag == "raise": Assign(value, ref raise, "UnrecognizedNoiseType"); break;
                default: Unknown(name); break;
            }
        }
        if (tag == "raise") Change("-raise", i => Decorator.Raise(i, size.Width, size.Height, raise));
        else if (tag == "border") Replace("-border", i => Decorator.Border(i, size.Width, size.Height, ComposeOperators.Parse(a.Compose)));
        else Replace("-frame", i => Decorator.Frame(i, size.Width, size.Height, size.X, size.Y, ComposeOperators.Parse(a.Compose)));
    }

    private void Cut(string tag, List<(string Name, string Value)> attributes)
    {
        Rect page = Image.Attributes.Page, r = tag == "repage" ? page : new(0, 0, Image.Width, Image.Height);
        string allowed = tag switch
        {
            "crop" => "gravity geometry width height x y ",
            "roll" => "geometry x y ",
            _ => "geometry width height x y ",
        };
        foreach ((string key, string value, string name) in Values(attributes))
            if (key == "geometry" && tag == "repage")
            {
                Rect region = default;
                GeometryFlags f = Geometry.ParseRect(value, ref region);
                if ((f & GeometryFlags.Width) != 0) (r.Width, r.Height) = (region.Width, (f & GeometryFlags.Height) != 0 ? region.Height : region.Width);
                bool relative = (f & GeometryFlags.Aspect) != 0;
                if ((f & GeometryFlags.X) != 0)
                {
                    r.X = relative ? r.X + region.X : region.X;
                    if (!relative && r.Width == 0 && region.X > 0) r.Width = Image.Width + region.X;
                }
                if ((f & GeometryFlags.Y) != 0)
                {
                    r.Y = relative ? r.Y + region.Y : region.Y;
                    if (!relative && r.Height == 0 && region.Y > 0) r.Height = Image.Height + region.Y;
                }
            }
            else if (!Place(key, value, ref r, allowed)) Unknown(name);
        if (attributes.Count == 0 && tag == "repage") return;
        switch (tag)
        {
            case "chop": Replace("-chop", i => Transform.Chop(i, r)); break;
            case "crop": Replace("-crop", i => Transform.Crop(i, r)); break;
            case "roll": Replace("-roll", i => Transform.Roll(i, r.X, r.Y)); break;
            default: Image.Attributes.Page = r; break;
        }
    }

    private void Scale(string tag, List<(string Name, string Value)> attributes)
    {
        Rect size = default;
        FilterType filter = FilterType.Undefined;
        double x = 72, y = 72;
        foreach ((string key, string value, string name) in Values(attributes))
            if (tag == "resample")
                switch (key)
                {
                    // A missing second number is a multiple of the first: none, as it is 0 before.
                    case "geometry": Pair(value, ref x, ref y, 0.0); break;
                    case "x-resolution": x = Number(value); break;
                    case "y-resolution": y = Number(value); break;
                    default: Unknown(name); break;
                }
            else if (key == "filter" && tag == "resize") Assign(value, ref filter, "UnrecognizedNoiseType");
            else if (!Place(key, value, ref size, "region geometry width height ")) Unknown(name);
        switch (tag)
        {
            case "resample" when attributes.Count == 0: break;
            case "resample":
                ImageAttributes a = Image.Attributes;
                double factor = a.Units == ResolutionUnits.PixelsPerCentimeter ? 2.54 : 1.0;
                int width = Samples(x, Image.Width, a.ResolutionX), height = Samples(y, Image.Height, a.ResolutionY);
                Replace("-resize", i => Resize.Apply(i, width, height, i.Attributes.Filter));
                break;

                int Samples(double wanted, int count, double resolution)
                    => (int)Math.Clamp(wanted * count / (factor * (resolution == 0.0 ? 72.0 : resolution)) + 0.5, 0, int.MaxValue);
            case "resize": Replace("-resize", i => Resize.Apply(i, size.Width, size.Height, filter)); break;
        }
    }

    private void Flood(string tag, List<(string Name, string Value)> attributes)
    {
        Image image = Image;
        ImageAttributes a = image.Attributes;
        Rect place = new(0, 0, image.Width, image.Height);
        PixelColor target = new(0, 0, 0);
        PixelColor fill = Top.Draw.Fill with { HasAlpha = true };
        double opacity = 0;
        bool border = false, matte = tag == "matte-floodfill";
        foreach ((string key, string value, string name) in Values(attributes))
            switch (key)
            {
                case "bordercolor":
                    Ignore(() => target = ColorParser.Parse(value));
                    border = true;
                    break;
                case "fill" when !matte: Ignore(() => fill = ColorParser.Parse(value)); break;
                case "opacity" when matte: opacity = Number(value); break;
                case "fuzz": a.Fuzz = Number(value); break;
                case "geometry" or "x" or "y":
                    Place(key, value, ref place, "geometry x y ");
                    target = image.GetPixel(Wrap(place.X, image.Width), Wrap(place.Y, image.Height));
                    break;
                default: Unknown(name); break;
            }
        if (matte) fill = fill with { Alpha = (float)opacity };
        Change("-floodfill", i => Painter.FloodFill(i, place.X, place.Y, target, fill, border), matte ? ChannelMask.Alpha : null);

        static int Wrap(int v, int size) => (v % size + size) % size;
    }

    private void Text(string tag, List<(string Name, string Value)> attributes)
    {
        DrawInfo info = Top.Draw.Clone();
        Affine current = info.Affine, affine = Affine.Identity;
        Rect place = default;
        // The original takes the cosine for the skew of drawings, where text has the tangent.
        Func<double, double> skew = tag == "annotate" ? Math.Tan : Math.Cos;
        foreach ((string key, string value, string name) in Values(attributes))
            switch (key)
            {
                case "affine":
                {
                    Span<double> v = [info.Affine.Sx, info.Affine.Rx, info.Affine.Ry, info.Affine.Sy, info.Affine.Tx, info.Affine.Ty];
                    int p = 0;
                    for (int i = 0; i < v.Length; i++)
                    {
                        while (p < value.Length && char.IsWhiteSpace(value[p])) p++;
                        v[i] = p < value.Length ? Geometry.ReadDouble(value, ref p) : 0.0;
                        if (p < value.Length && value[p] == ',') p++;
                    }
                    info.Affine = new(v[0], v[1], v[2], v[3], v[4], v[5]);
                    break;
                }
                case "align":
                    if (Parse(value, out TextAlign align, "UnrecognizedAlignType")) info.Align = align;
                    break;
                case "antialias":
                    if (Parse(value, out bool antialias, "UnrecognizedBooleanType")) info.StrokeAntialias = info.TextAntialias = antialias;
                    break;
                case "density": info.Density = value; break;
                case "encoding": break;
                case "fill": Ignore(() => info.Fill = ColorParser.Parse(value)); break;
                case "family": info.Family = value; break;
                case "font": info.Font = value; break;
                case "geometry":
                    Ignore(() =>
                    {
                        if (tag == "annotate") ImageGeometry.ParseGravity(Image, value, out place);
                        else ImageGeometry.ParsePage(Image, value, out place);
                    });
                    break;
                case "gravity":
                    if (Parse(value, out Gravity gravity, "unrecognized gravity type")) info.Gravity = gravity;
                    break;
                case "points" when tag == "draw":
                    info.Primitive += string.Equals(info.Primitive, "path", StringComparison.OrdinalIgnoreCase) ? $" '{value}'" : $" {value}";
                    break;
                case "pointsize": info.PointSize = Number(value); break;
                case "primitive" when tag == "draw": info.Primitive = value; break;
                case "rotate":
                {
                    double angle = Radians(value);
                    affine = affine with { Sx = Math.Cos(angle), Rx = Math.Sin(angle), Ry = -Math.Sin(angle), Sy = Math.Cos(angle) };
                    break;
                }
                case "scale":
                {
                    double sx = 0, sy = 1;
                    Pair(value, ref sx, ref sy);
                    affine = affine with { Sx = sx, Sy = sy };
                    break;
                }
                case "skewx": affine = affine with { Ry = skew(Radians(value)) }; break;
                case "skewy": affine = affine with { Rx = skew(Radians(value)) }; break;
                case "stretch":
                    if (Parse(value, out FontStretch stretch, "unrecognized stretch type")) info.Stretch = stretch;
                    break;
                case "stroke": Ignore(() => info.Stroke = ColorParser.Parse(value)); break;
                case "strokewidth": info.StrokeWidth = Whole(value); break;
                case "style":
                    if (Parse(value, out FontStyle style, "unrecognized style type")) info.Style = style;
                    break;
                case "text" when tag == "draw": info.Primitive += $" '{value}'"; break;
                case "text": info.Text = value; break;
                case "translate":
                {
                    double tx = 0, ty = 1;
                    Pair(value, ref tx, ref ty);
                    affine = affine with { Tx = tx, Ty = ty };
                    break;
                }
                case "undercolor": Ignore(() => info.Undercolor = ColorParser.Parse(value)); break;
                case "weight": info.Weight = Whole(value); break;
                case "x": place.X = Whole(value); break;
                case "y": place.Y = Whole(value); break;
                default: Unknown(name); break;
            }
        info.Affine = new(
            affine.Sx * current.Sx + affine.Ry * current.Rx, affine.Rx * current.Sx + affine.Sy * current.Rx,
            affine.Sx * current.Ry + affine.Ry * current.Sy, affine.Rx * current.Ry + affine.Sy * current.Sy,
            affine.Sx * current.Tx + affine.Ry * current.Ty + affine.Tx, affine.Rx * current.Tx + affine.Sy * current.Ty + affine.Ty);
        switch (tag)
        {
            case "annotate" when info.Text is not null:
                Change("-annotate", i => AnnotatePainter.Annotate(i, info, place.X, place.Y, (place.Width, place.Height)));
                break;
            case "draw" when info.Primitive is not null:
                Ignore(() => OperatorTable.RunAs("-draw", new() { Images = [Image], Settings = Settings }, i => MvgInterpreter.Draw(i, info)));
                break;
            case "query-font-metrics" when info.Text is not null: Report(() => StoreMetrics(info)); break;
        }

        static double Radians(string text) => PrimitiveTracer.Radians(Number(text) % 360.0);
    }

    private void StoreMetrics(DrawInfo info)
    {
        TextMetrics m = AnnotatePainter.Measure(info);
        Store("pixels_per_em.x", m.XPixelsPerEm);
        Store("pixels_per_em.y", m.YPixelsPerEm);
        Store("ascent", m.Ascent);
        Store("descent", m.Descent);
        Store("width", m.Width);
        Store("height", m.Height);
        Store("max_advance", m.MaxAdvance);
        Store("bounds.x1", m.Bounds.X1);
        Store("bounds.y1", m.Bounds.Y1);
        Store("bounds.x2", m.Bounds.X2);
        Store("bounds.y2", m.Bounds.Y2);
        Store("origin.x", m.Origin.X);
        Store("origin.y", m.Origin.Y);

        void Store(string name, double value) => Top.Attributes.Attributes.Properties["msl:font-metrics." + name] = MvgReader.FormatG(value);
    }

    private void Compose(List<(string Name, string Value)> attributes)
    {
        Image image = Image;
        ComposeOperator compose = ComposeOperator.Over;
        Image? found = null;
        foreach ((string key, string value, _) in Values(attributes))
            if (key == "compose")
            {
                try { compose = ComposeOperators.Parse(value); }
                catch (MagickException) { Error("UnrecognizedComposeType", value); }
            }
            else if (key == "image") found = Find(value) ?? found;
        if (found is null) return;
        Image? source = found.Clone(), rotated = null;
        ChannelMask channel = ChannelMask.Default;
        Rect place = new(0, 0, image.Width, image.Height);
        try
        {
            foreach ((string key, string value, string name) in Values(attributes))
                switch (key)
                {
                    case "compose" or "image": break;
                    case "blend": source.Attributes.SetArtifact("compose:args", value); break;
                    case "channel": AssignChannel(value, ref channel); break;
                    case "color": Ignore(() => source.Attributes.Background = ColorParser.Parse(value)); break;
                    case "gravity":
                        if (Parse(value, out Gravity gravity, "unrecognized gravity type")) image.Attributes.Gravity = gravity;
                        break;
                    case "mask":
                        if (Find(value) is not { } mask) break;
                        Ignore(() =>
                        {
                            ImageTypes.SetType(source, ImageType.TrueColorAlpha, Settings);
                            Compositor.Composite(source, mask, ComposeOperator.CopyAlpha, true, 0, 0);
                        });
                        break;
                    case "opacity":
                        float opacity = Whole(value);
                        if (compose == ComposeOperator.Dissolve)
                        {
                            image.Attributes.SetArtifact("compose:args", value);
                            source.AddAlpha();
                            ReplaceAlpha(source, Quantum.Opaque, opacity);
                        }
                        else
                        {
                            image.Attributes.SetArtifact("compose:args", value);
                            ReplaceAlpha(source, null, opacity);
                        }
                        break;
                    case "rotate":
                        rotated?.Dispose();
                        rotated = source.Clone();
                        Ignore(() => Shear.Rotate(rotated, Number(value)));
                        break;
                    case "tile":
                        if (!Parse(value, out bool _, "UnrecognizedBooleanType")) break;
                        Image tile = rotated ?? source;
                        tile.Attributes.SetArtifact("compose:outside-overlay", "false");
                        for (int ty = 0; ty < image.Height; ty += source.Height)
                            for (int tx = 0; tx < image.Width; tx += source.Width) Paint(tile, tx, ty);
                        rotated?.Dispose();
                        rotated = null;
                        break;
                    default:
                        if (!Place(key, value, ref place, "geometry x y ")) Unknown(name);
                        break;
                }
            place = place with { Width = source.Width, Height = source.Height };
            Geometry.AdjustForGravity(image.Width, image.Height, image.Attributes.Gravity, ref place);
            ChannelMask before = image.Attributes.ChannelMask;
            image.Attributes.ChannelMask = channel;
            image.Attributes.StorageClass = StorageClass.Direct;
            if (rotated is null) Paint(source, place.X, place.Y);
            // The sizes are unsigned: half of a negative difference is a very large number, which wraps around.
            else Paint(rotated, place.X - Half(rotated.Width - source.Width), place.Y - Half(rotated.Height - source.Height));
            image.Attributes.ChannelMask = before;
        }
        finally
        {
            source.Dispose();
            rotated?.Dispose();
        }

        void Paint(Image what, int x, int y) => Ignore(() => Compositor.Composite(image, what, compose, true, x, y));

        static int Half(int difference) => difference / 2;
    }

    /// <summary>Gives pixels an alpha: all, or those that have a certain one.</summary>
    private static void ReplaceAlpha(Image image, float? only, float alpha)
    {
        image.AddAlpha();
        for (int y = 0; y < image.Height; y++)
        {
            Span<float> row = image.MutableRow(y);
            for (int i = image.AlphaIndex; i < row.Length; i += image.Channels)
                if (only is null || row[i] == only) row[i] = alpha;
        }
    }

    private void Write(List<(string Name, string Value)> attributes)
    {
        ImageAttributes a = Image.Attributes;
        string file = a.SourceName.Length > 0 ? a.SourceName : a.FileName;
        foreach ((string key, string value, string name) in Values(attributes))
            if (key == "filename") file = value;
            else Set(name, value);
        if (attributes.Count == 0) return;
        if (file.StartsWith("msl:", StringComparison.OrdinalIgnoreCase))
        {
            Error("unable to write file", file);
            return;
        }
        Report(() => ImageFile.WriteList(Top.Images, file, Settings));
        // What was learnt about the format of one file stays for the next.
        if (Top.Images.Count > 1 && !ImageFile.Adjoins(Image, file)) Settings.Options["adjoin"] = "false";
    }
}
