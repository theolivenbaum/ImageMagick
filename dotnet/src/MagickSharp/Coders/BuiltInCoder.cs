using System.Buffers;

namespace MagickSharp.Coders;

/// <summary>rose:, logo:, wizard:, granite: and netscape:, or magick:NAME (coders/magick.c). The files are embedded.</summary>
internal sealed class BuiltInCoder : IPseudoCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MAGICK", "LOGO", "GRANITE", "NETSCAPE", "ROSE", "WIZARD"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    /// <summary>A built-in image goes by its name instead of a path.</summary>
    internal static string NameOf(string? format, string path)
        => format?.ToUpperInvariant() is "LOGO" or "GRANITE" or "NETSCAPE" or "ROSE" or "WIZARD" ? format.ToUpperInvariant() : path;

    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        string name = (format.Equals("MAGICK", StringComparison.OrdinalIgnoreCase) ? specification : format).ToLowerInvariant();
        if (!Formats.Skip(1).Contains(name.ToUpperInvariant())) throw new MagickException($"unrecognized image format `{specification}'");
        using Stream resource = typeof(BuiltInCoder).Assembly.GetManifestResourceStream(name)!;
        byte[] data = new byte[resource.Length];
        resource.ReadExactly(data);
        return ImageFile.Read(data, name == "rose" ? "PNM" : "GIF", settings);
    }

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        => throw new MagickException($"'{format}' names a built-in image and cannot be read from data");

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format '{format}'");
}
