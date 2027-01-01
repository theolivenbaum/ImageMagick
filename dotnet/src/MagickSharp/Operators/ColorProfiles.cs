using System.IO.Enumeration;
using MagickSharp.Coders;
using MagickSharp.Icc;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterProfiles(OperatorTable table)
    {
        table.List("-profile", 1, static (context, args) =>
        {
            if (context.Images.Count == 0) return;
            foreach ((string name, byte[] data) in ColorProfiles.Load(args[0], args.Settings))
            {
                if (name.Equals("xmp", StringComparison.OrdinalIgnoreCase))
                {
                    ImageAttributes probe = new();
                    probe.Profiles["xmp"] = data;
                    bool dropped = Compositor.IsTrue(context.Settings.Option("xmp:validate"));
                    if (Coders.Metadata.XmpProfile.Load(probe) is { } problem && !dropped) context.Settings.Session.Warn(problem);
                }
                Session session = context.Settings.Session;
                if (session.CollectsErrors && name.ToUpperInvariant() is ("ICC" or "ICM") && IccProfile.WhyInvalid(data) is { } reason)
                {
                    // The images stay as they are; only the older programs count that as an error.
                    foreach (Image image in context.Images)
                    {
                        session.Warn($"unable to transform colorspace `{image.Attributes.FileName}', {reason}");
                        if (session.IsOlder) session.Error($"ColorspaceColorProfileMismatch `{name.ToLowerInvariant()}'");
                        else session.Warn($"ColorspaceColorProfileMismatch `{name.ToLowerInvariant()}'");
                    }
                    continue;
                }
                foreach (Image image in context.Images)
                {
                    ColorProfiles.Apply(image, name, data);
                    if (name.Equals("xmp", StringComparison.OrdinalIgnoreCase)) Coders.Metadata.XmpProfile.Validate(image.Attributes, context.Settings, args[0][(args[0].IndexOf(':') + 1)..]);
                }
            }
            // The original keeps the file as a picture in the registry, which listings show.
            context.Settings.Session.SetValue("cache:" + args[0], args[0][(args[0].IndexOf(':') + 1)..]);
        });
        table.Each("+profile", 1, static (image, args) => ColorProfiles.Remove(image, args[0]));
    }
}

/// <summary>Embedded profiles: ProfileImage() of MagickCore/profile.c.</summary>
public static class ColorProfiles
{
    /// <summary>
    /// Attaches a profile. A colour profile ("icc") first converts the pixels from the one the image already has; the
    /// artifact "black-point-compensation" and the rendering intent of the image control how.
    /// </summary>
    public static void Apply(Image image, string name, byte[] data)
    {
        ImageAttributes a = image.Attributes;
        name = name.ToLowerInvariant();
        if (name is not ("icc" or "icm"))
        {
            if (data.Length > 0) Coders.Metadata.ProfileReader.Set(a, name, data);
            return;
        }
        byte[]? present = a.Profiles.GetValueOrDefault("icc");
        if (present is not null && present.AsSpan().SequenceEqual(data)) return;
        IccProfile profile = new(data);
        if (present is not null || profile.Class == IccClass.Link)
        {
            IccIntent intent = a.RenderingIntent switch
            {
                RenderingIntent.Absolute => IccIntent.Absolute,
                RenderingIntent.Relative => IccIntent.Relative,
                RenderingIntent.Saturation => IccIntent.Saturation,
                _ => IccIntent.Perceptual,
            };
            bool compensate = Compositor.IsTrue(a.Artifacts.GetValueOrDefault("black-point-compensation"));
            if (present is null) IccTransform.Apply(image, profile, null, intent, compensate);
            else IccTransform.Apply(image, new IccProfile(present), profile, intent, compensate);
        }
        if (present is not null || profile.Class != IccClass.Link) a.Profiles[name == "icm" && present is null ? "icc" : name] = data;
    }

    /// <summary>
    /// Drops the profiles whose names match one of the patterns, which are separated by commas or spaces. "!NAME" in front
    /// of a pattern keeps that profile.
    /// </summary>
    public static void Remove(Image image, string patterns)
    {
        string[] list = patterns.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        foreach (string name in image.Attributes.Profiles.Keys.ToList())
        {
            foreach (string pattern in list)
            {
                if (pattern[0] == '!' && name.Equals(pattern[1..], StringComparison.OrdinalIgnoreCase)) break;
                if (!FileSystemName.MatchesSimpleExpression(pattern, name)) continue;
                Coders.Metadata.ProfileReader.Remove(image.Attributes, name);
                break;
            }
        }
    }

    /// <summary>The profiles in a file: a profile by itself, or all those of an image.</summary>
    internal static List<KeyValuePair<string, byte[]>> Load(string file, MagickSettings settings)
    {
        int colon = file.IndexOf(':');
        string name = Path.GetExtension(file).TrimStart('.');
        if (colon > 1 && !File.Exists(file)) (name, file) = (file[..colon], file[(colon + 1)..]);
        byte[] data = File.ReadAllBytes(file);
        if (IccProfile.Matches(data)) return [new("icc", data)];
        if (name.ToLowerInvariant() is "icc" or "icm" or "xmp" or "exif" or "iptc" or "8bim" or "app1") return [new(name, data)];
        List<Image> images = ImageFile.Read(data, null, settings);
        List<KeyValuePair<string, byte[]>> profiles = [.. images[0].Attributes.Profiles];
        foreach (Image image in images) image.Dispose();
        return profiles;
    }
}
