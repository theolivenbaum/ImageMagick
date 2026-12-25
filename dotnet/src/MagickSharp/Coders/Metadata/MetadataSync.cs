using System.Globalization;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Metadata;

/// <summary>Keeps attributes, properties and embedded profiles in step when an image is read and written.</summary>
internal static class MetadataSync
{
    /// <summary>What GetImageProperty() derives from a profile when a property of this name is asked for.</summary>
    internal static void Load(Image image, string property, Session? session = null)
    {
        ImageAttributes a = image.Attributes;
        if (a.Profiles.Count == 0) return;
        if (Is("exif:")) ExifProfile.Load(a, property);
        else if (Is("icc:") || Is("icm:")) IccDescription.Load(a);
        else if (Is("iptc:")) PhotoshopResources.LoadIptc(a, property);
        else if (Is("xmp:"))
        {
            if (XmpProfile.Load(a) is { } problem) session?.Warn(problem);
        }
        else if (Is("8bim:")) PhotoshopResources.Load(image, property);

        bool Is(string prefix) => property.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What ReadImage() does after every decoder: properties from the profiles, and orientation, resolution, chromaticities
    /// and gamma from those properties.
    /// </summary>
    internal static void AfterRead(Image image, MagickSettings settings)
    {
        ImageAttributes a = image.Attributes;
        foreach (string property in (ReadOnlySpan<string>)["exif:*", "icc:*", "iptc:*"]) Load(image, property);
        if (!Compositor.IsTrue(settings.Option("xmp:validate"))) Load(image, "xmp:*", settings.Session);
        Dictionary<string, string> p = a.Properties;
        if (p.Count == 0) return;
        bool exif = settings.Option("exif:sync-image") is not { } e || !Compositor.IsFalse(e);
        bool tiff = settings.Option("tiff:sync-image") is not { } t || !Compositor.IsFalse(t);

        if (exif && p.Remove("exif:Orientation", out string? orientation) || tiff && p.Remove("tiff:Orientation", out orientation))
        {
            int position = 0;
            double value = Geometry.ReadDouble(orientation, ref position);
            a.Orientation = value is >= 0 and <= 8 ? (Orientation)(int)value : Orientation.Undefined;
        }
        if (!(exif && Resolution(a, "exif:")) && tiff) Resolution(a, "tiff:");
        if (!exif) return;

        bool profiled = p.ContainsKey("png:sRGB") || p.ContainsKey("png:iCCP");
        Span<double> xy = stackalloc double[6];
        if (!profiled && !p.ContainsKey("png:cHRM"))
        {
            if (Rationals(p.GetValueOrDefault("exif:WhitePoint"), xy[..2]) && IsValid(xy[..2]))
            {
                a.Chromaticity = a.Chromaticity with { WhiteX = xy[0], WhiteY = xy[1] };
                p.Remove("exif:WhitePoint");
            }
            if (Rationals(p.GetValueOrDefault("exif:PrimaryChromaticities"), xy) && IsValid(xy))
            {
                a.Chromaticity = a.Chromaticity with { RedX = xy[0], RedY = xy[1], GreenX = xy[2], GreenY = xy[3], BlueX = xy[4], BlueY = xy[5] };
                p.Remove("exif:PrimaryChromaticities");
            }
        }
        if (!profiled && !p.ContainsKey("png:gAMA") && Rationals(p.GetValueOrDefault("exif:Gamma"), xy[..1])
            && xy[0] is >= 100000.0 / 2147483647.0 and <= 100000.0)
        {
            a.Gamma = 1 / xy[0];
            p.Remove("exif:Gamma");
        }

        static bool IsValid(ReadOnlySpan<double> xy)
        {
            for (; xy.Length >= 2; xy = xy[2..]) if (xy[0] < 0 || xy[1] <= 0 || xy[0] + xy[1] > 1) return false;
            return true;
        }
    }

    /// <summary>SyncResolutionFromProperties() for one family of properties.</summary>
    private static bool Resolution(ImageAttributes a, string family)
    {
        Dictionary<string, string> p = a.Properties;
        string? x = p.GetValueOrDefault(family + "XResolution"), y = p.GetValueOrDefault(family + "YResolution");
        if (x is null && y is null) return false;
        if (x is null || y is null) return true;
        a.ResolutionX = Value(x, a.ResolutionX);
        a.ResolutionY = Value(y, a.ResolutionY);
        switch (p.GetValueOrDefault(family + "ResolutionUnit"))
        {
            case null: break;
            case "1": a.Units = ResolutionUnits.Undefined; break;
            case "2": a.Units = ResolutionUnits.PixelsPerInch; break;
            case "3": a.Units = ResolutionUnits.PixelsPerCentimeter; break;
            case { } text when OptionParser.TryEnum(text, out ResolutionUnits units): a.Units = units; break;
        }
        foreach (string name in (ReadOnlySpan<string>)["XResolution", "YResolution", "ResolutionUnit"]) p.Remove(family + name);
        return true;

        static double Value(string text, double old)
        {
            GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
            double rho = (f & GeometryFlags.Width) != 0 ? g.Rho : old, sigma = (f & GeometryFlags.Height) != 0 ? g.Sigma : 1;
            if (text.Contains(',')) return rho + sigma / 1000;
            return sigma != 0 ? rho / sigma : old;
        }
    }

    /// <summary>ParseEXIFRationals(): exactly this many values such as "22/10", separated by commas.</summary>
    private static bool Rationals(string? text, Span<double> values)
    {
        if (text is null) return false;
        string[] parts = text.Split(',');
        if (parts.Length != values.Length) return false;
        for (int i = 0; i < parts.Length; i++)
        {
            string[] f = parts[i].Split('/');
            double divisor = 1;
            if (f.Length > 2 || !Number(f[0], out double v) || f.Length == 2 && !Number(f[1], out divisor) || divisor == 0) return false;
            values[i] = v / divisor;
            if (!double.IsFinite(values[i])) return false;
        }
        return true;

        static bool Number(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>SyncImageProfiles(): brings the profiles up to date with the image before it is written.</summary>
    internal static void BeforeWrite(Image image)
    {
        ImageAttributes a = image.Attributes;
        if (a.Profiles.TryGetValue("8bim", out byte[]? resources)) PhotoshopResources.Update(image, a.Profiles["8bim"] = [.. resources]);
        if (a.Profiles.TryGetValue("exif", out byte[]? exif)) ExifProfile.Update(image, a.Profiles["exif"] = [.. exif]);
        if (a.Profiles.TryGetValue("xmp", out byte[]? xmp)) a.Profiles["xmp"] = XmpProfile.Update(a, xmp);
    }
}
