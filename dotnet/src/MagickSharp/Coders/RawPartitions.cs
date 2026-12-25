namespace MagickSharp.Coders;

/// <summary>-interlace partition: raw files with one file per channel, named by the channel in place of the extension.</summary>
internal static class RawPartitions
{
    /// <summary>The names of the files in the order of the planes, or null when the image is in one file.</summary>
    public static string[]? Names(string? format, string path, MagickSettings settings)
    {
        if (settings.Interlace != Interlace.Partition || path is "" or "-") return null;
        string[]? channels = format switch
        {
            "RGB" or "BGR" => ["R", "G", "B"],
            "RGBA" or "RGBO" or "BGRA" or "BGRO" => ["R", "G", "B", "A"],
            "GRAY" => ["G"],
            "GRAYA" => ["G", "A"],
            "CMYK" => ["C", "M", "Y", "K"],
            "CMYKA" => ["C", "M", "Y", "K", "A"],
            "YCBCR" => ["Y", "Cb", "Cr"],
            "YCBCRA" => ["Y", "Cb", "Cr", "A"],
            _ => null,
        };
        return channels is null ? null : Array.ConvertAll(channels, c => $"{new PathParts(path).Root}.{c}");
    }

    /// <summary>Joins the files to one with a plane after another. Only the first image is read, as in the original.</summary>
    public static byte[] Read(string[] names, string format, MagickSettings settings, out MagickSettings planar)
    {
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        if (size.Width <= 0 || size.Height <= 0) throw new MagickException("must specify image size");
        int depth = settings.Depth ?? 16;
        if (string.Equals(settings.Option("quantum:format"), "floating-point", StringComparison.OrdinalIgnoreCase)) depth = depth <= 16 ? 16 : 32;
        int plane = CoderSupport.Size(((long)size.Width * depth + 7) / 8 * size.Height);
        // Blue is read first in BGR files. The offset is that of the first file, in CMYK files of all.
        bool reversed = format.StartsWith("BGR", StringComparison.Ordinal), ink = format.StartsWith("CMYK", StringComparison.Ordinal);
        ReadOnlySpan<int> order = reversed ? [2, 1, 0, 3] : [0, 1, 2, 3, 4];
        byte[] planes = [];
        string? problem = null;
        for (int k = 0; k < names.Length; k++)
        {
            int i = order[k];
            byte[] file = ImageFile.ReadBytes(names[i]);
            int start = k == 0 || ink ? Math.Clamp(size.X, 0, file.Length) : 0;
            if (file.Length - start < plane)
            {
                if (problem is not null) settings.Session.Error(problem);
                problem = $"unexpected end-of-file '{names[i]}': Invalid argument";
                // The other files are still read.
                if (reversed || ink) break;
                continue;
            }
            if (planes.Length == 0) planes = new byte[CoderSupport.Size((long)plane * names.Length)];
            file.AsSpan(start, plane).CopyTo(planes.AsSpan(i * plane));
        }
        if (problem is not null) throw new MagickException(problem);
        planar = settings.Clone();
        planar.Size = $"{size.Width}x{size.Height}";
        planar.Interlace = Interlace.Plane;
        return planes;
    }

    /// <summary>Writes every image into the same files, one after another.</summary>
    /// <returns>The size of the last file.</returns>
    public static long Write(string[] names, IReadOnlyList<Image> images, string format, MagickSettings settings)
    {
        MagickSettings planar = settings.Clone();
        planar.Interlace = Interlace.Plane;
        using PooledBufferWriter w = new();
        long size = 0;
        FileStream[] files = new FileStream[names.Length];
        try
        {
            foreach (Image image in images)
            {
                w.Clear();
                ImageFile.Write([image], w, format, planar);
                int plane = w.WrittenSpan.Length / names.Length;
                for (int i = 0; i < names.Length; i++)
                {
                    try
                    {
                        files[i] ??= File.Create(names[i]);
                        files[i].Write(w.WrittenSpan.Slice(i * plane, plane));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new MagickException(ImageFile.CannotOpen(names[i], e)); }
                }
                size += plane;
            }
        }
        finally { foreach (FileStream? f in files) f?.Dispose(); }
        return size;
    }
}
