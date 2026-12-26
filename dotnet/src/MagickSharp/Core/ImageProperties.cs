using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>GetImageProperty() and SetImageProperty(): named values of an image, some of which are its attributes.</summary>
public static class ImageProperties
{
    private static readonly System.Collections.Frozen.FrozenSet<string> ReadOnly = System.Collections.Frozen.FrozenSet.ToFrozenSet(
        ["channels", "delay_units", "height", "kurtosis", "magick", "max", "mean", "min", "opaque", "size", "skewness", "scenes",
            "standard-deviation", "version", "width"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A property by name. Names such as "exif:Model", "iptc:2:120", "xmp:Lens", "icc:description" and "8bim:1999,2998:#1" come
    /// from the embedded profiles; a pattern such as "exif:*" only makes all of a family available as properties.
    /// </summary>
    public static string? Get(Image image, string name) => Get(image, name, null);

    internal static string? Get(Image image, string name, Session? session)
    {
        Dictionary<string, string> properties = image.Attributes.Properties;
        bool pattern = name.Length > 2 && name.EndsWith(":*", StringComparison.Ordinal);
        if (!pattern && (properties.TryGetValue(name, out string? value) || !name.Contains(':'))) return value;
        Coders.Metadata.MetadataSync.Load(image, name, session);
        return pattern ? null : properties.GetValueOrDefault(name);
    }

    /// <summary>
    /// -set: a value for an attribute such as "colorspace", "page" or "delay", or else a free-form property. Returns false,
    /// changing nothing, where the original warns: read-only names and values it does not know.
    /// </summary>
    public static bool Set(Image image, string name, string? value) => Set(image, name, value, new());

    internal static bool Set(Image image, string name, string? value, Session session)
    {
        ImageAttributes a = image.Attributes;
        if (value is null) return a.Properties.Remove(name);
        if (name.Length <= 1 || name.Length > 2 && name.EndsWith(":*", StringComparison.Ordinal))
        {
            session.Warn($"attempt to set read-only property `{(name.Length == 0 ? "(null)" : name)}'");
            return false;
        }
        if (ReadOnly.Contains(name))
        {
            session.Warn($"attempt to set read-only property `{name}'");
            return false;
        }
        switch (name.ToLowerInvariant())
        {
            case "background":
                // The original keeps the text as a property as well.
                if (ColorParser.TryParse(value, out PixelColor color, out string rejected)) a.Background = color;
                else session.Warn($"unrecognized color `{rejected}'");
                break;
            case "colorspace":
                if (!OptionParser.TryEnum(value, out Colorspace colorspace)) return false;
                bool tainted = image.IsTainted;
                ColorspaceTransform.Assign(image, colorspace);
                image.IsTainted = tainted;
                return true;
            case "compose": a.Compose = value; return true;
            case "compress": a.Compression = value; return true;
            case "delay": SetDelay(a, value); return true;
            case "density": SetDensity(a, value); return true;
            case "depth": a.Depth = OptionParser.Integer(value); return true;
            case "dispose": return Assign<DisposeMethod>(value, v => a.Dispose = v);
            case "gamma": a.Gamma = OptionParser.Number(value); return true;
            case "gravity": return Assign<Gravity>(value, v => a.Gravity = v);
            case "intensity": return Assign<PixelIntensity>(value, v => a.Intensity = v);
            case "intent" or "rendering-intent": return Assign<RenderingIntent>(value, v => a.RenderingIntent = v);
            case "interpolate": return Assign<InterpolateMethod>(value, v => a.Interpolate = v);
            case "loop": a.Iterations = OptionParser.Integer(value); return true;
            case "page":
                Rect page = a.Page;
                PageGeometry.Apply(value, ref page);
                a.Page = page;
                return true;
            case "tile-offset": return true;    // taken from the setting here
            case "type": return Assign<ImageType>(value, v => a.Type = v);
            case "units": return Assign<ResolutionUnits>(value, v => a.Units = v);
        }
        a.Properties[name] = value;
        return true;

        static bool Assign<T>(string text, Action<T> set) where T : struct, Enum
        {
            if (!OptionParser.TryEnum(text, out T v)) return false;
            set(v);
            return true;
        }
    }

    /// <summary>A delay "DELAY[xTICKS]", with ">" or "&lt;" to only shorten or lengthen the present one.</summary>
    internal static void SetDelay(ImageAttributes a, string text)
    {
        GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
        int delay = (int)Math.Clamp(Math.Floor(g.Rho + 0.5), 0, int.MaxValue);
        a.Delay = (f & GeometryFlags.Greater) != 0 ? Math.Min(a.Delay, delay) : (f & GeometryFlags.Less) != 0 ? Math.Max(a.Delay, delay) : delay;
        if ((f & GeometryFlags.Sigma) != 0 && g.Sigma >= 0.5) a.TicksPerSecond = (int)Math.Min(Math.Floor(g.Sigma + 0.5), int.MaxValue);
    }

    internal static void SetDensity(ImageAttributes a, string text)
    {
        GeometryFlags f = Geometry.Parse(text, out GeometryInfo g);
        if ((f & GeometryFlags.Rho) != 0) a.ResolutionX = g.Rho;
        a.ResolutionY = (f & GeometryFlags.Sigma) != 0 ? g.Sigma : a.ResolutionX;
    }

    /// <summary>SignatureImage(): SHA-256 over the samples as fractions of the range.</summary>
    internal static string Signature(Image image)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        bool[] update = new bool[image.Channels];
        image.GetUpdateFlags(update);
        byte[] bytes = new byte[(image.Stride + image.Width * image.MetaChannels) * 4];
        float[]? read = image.Masks?.Read;
        bool[] meta = new bool[image.MetaChannels];
        for (int m = 0; m < meta.Length; m++) meta[m] = image.UpdatesMeta(m);
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            int n = 0;
            for (int i = 0; i < row.Length; i++)
            {
                int x = i / update.Length, c = i % update.Length;
                if (!PixelMasks.IsReadable(read, y * image.Width + x)) continue;
                if (update[c]) Add(row[i], ref n);
                if (c < update.Length - 1) continue;
                for (int m = 0; m < meta.Length; m++) if (meta[m]) Add(image.MetaRow(m, y)[x], ref n);
            }

            hash.AppendData(bytes.AsSpan(0, n));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Add(float sample, ref int n)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(n), (float)(Quantum.Scale * sample));
            n += 4;
        }
    }
}
