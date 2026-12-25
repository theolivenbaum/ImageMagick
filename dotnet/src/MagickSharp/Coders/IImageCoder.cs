using System.Buffers;

namespace MagickSharp.Coders;

/// <summary>
/// An image format. Implementations must be stateless and thread-safe, and must treat input as hostile: validate every
/// size and offset, and throw <see cref="MagickException"/> for corrupt data.
/// </summary>
public interface IImageCoder
{
    /// <summary>Upper-case format names handled ("PNG", "PNG24", ...). The first is the canonical one.</summary>
    IReadOnlyList<string> Formats { get; }
    bool CanWrite { get; }
    /// <summary>Whether the leading bytes identify this format.</summary>
    bool Matches(ReadOnlySpan<byte> header);
    /// <param name="format">Requested format name, or the canonical one when sniffed.</param>
    List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings);
    void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings);
}

/// <summary>Format lookup plus file and memory entry points.</summary>
public static class ImageFile
{
    private static readonly List<IImageCoder> Coders = Build();

    private static List<IImageCoder> Build()
    {
        List<IImageCoder> l = [];
        BuiltinCoders.RegisterAll(l);
        return l;
    }

    public static IEnumerable<string> SupportedFormats => Coders.SelectMany(c => c.Formats);

    public static IImageCoder? Find(string format)
        => Coders.Find(c => c.Formats.Contains(format, StringComparer.OrdinalIgnoreCase));

    public static List<Image> Read(ReadOnlyMemory<byte> data, string? format = null, MagickSettings? settings = null)
    {
        IImageCoder? coder = format is null ? null : Find(format);
        if (format is null)
        {
            ReadOnlySpan<byte> head = data.Span[..Math.Min(data.Length, 512)];
            foreach (IImageCoder c in Coders) if (c.Matches(head)) { coder = c; break; }
        }
        if (coder is null) throw new MagickException($"no decode delegate for this image format '{format ?? "?"}'");
        format ??= coder.Formats[0];
        List<Image> images = coder.Read(data, format.ToUpperInvariant(), settings ?? new());
        foreach (Image i in images)
        {
            ImageAttributes a = i.Attributes;
            a.Format = format.ToUpperInvariant();
            // ReadImage(): an unset canvas is the image itself.
            Rect page = a.Page;
            if (page.Width == 0) page.Width = i.Width;
            if (page.Height == 0) page.Height = i.Height;
            a.Page = page;
        }
        return images;
    }

    /// <summary>Reads "path", "FORMAT:path", or a pseudo image such as "xc:red".</summary>
    public static List<Image> ReadFile(string spec, MagickSettings? settings = null)
    {
        (string? prefix, string path) = SplitPrefix(spec);
        IImageCoder? coder = prefix is null ? null : Find(prefix);
        if (coder is IPseudoCoder pseudo)
        {
            List<Image> created = pseudo.Read(path, prefix!, settings ?? new());
            if (settings?.Depth is { } depth) foreach (Image i in created) i.Attributes.Depth = depth;
            return created;
        }
        byte[] data = File.ReadAllBytes(path);
        List<Image> images;
        try { images = Read(data, prefix, settings); }
        catch (MagickException) when (prefix is null && ExtensionOf(path) is { } e && Find(e) is { } byName && !SniffsAsKnown(data))
        {
            images = Read(data, byName.Formats[0], settings);
        }
        foreach (Image i in images) i.Attributes.FileName = path;
        return images;
    }

    public static void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings? settings = null)
    {
        IImageCoder? coder = Find(format);
        if (coder is not { CanWrite: true }) throw new MagickException($"no encode delegate for this image format '{format}'");
        coder.Write(images, output, format.ToUpperInvariant(), settings ?? new());
    }

    public static void WriteFile(IReadOnlyList<Image> images, string spec, MagickSettings? settings = null)
    {
        (string? prefix, string path) = SplitPrefix(spec);
        string format = prefix ?? ExtensionOf(path) ?? images[0].Attributes.Format;
        using PooledBufferWriter w = new();
        Write(images, w, format, settings);
        using FileStream f = File.Create(path);
        f.Write(w.WrittenSpan);
    }

    private static bool SniffsAsKnown(byte[] data)
    {
        foreach (IImageCoder c in Coders) if (c.Matches(data.AsSpan(0, Math.Min(data.Length, 512)))) return true;
        return false;
    }

    private static string? ExtensionOf(string path) => Path.GetExtension(path) is { Length: > 1 } e ? e[1..] : null;

    private static (string? Prefix, string Path) SplitPrefix(string spec)
    {
        int colon = spec.IndexOf(':');
        // A single letter before ':' is a drive, not a format.
        if (colon <= 1 || spec.AsSpan(0, colon).ContainsAnyExcept(PrefixCharacters)) return (null, spec);
        return Find(spec[..colon]) is null ? (null, spec) : (spec[..colon].ToUpperInvariant(), spec[(colon + 1)..]);
    }

    private static readonly System.Buffers.SearchValues<char> PrefixCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");
}

/// <summary>A coder whose "path" is a specification rather than a file (xc:, gradient:, ...).</summary>
public interface IPseudoCoder : IImageCoder
{
    List<Image> Read(string specification, string format, MagickSettings settings);
}
