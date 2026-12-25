using System.Buffers;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    static partial void RegisterMask(OperatorTable table)
    {
        table.List("-read-mask", 1, static (context, args) => SetFromFile(context, args, read: true));
        table.List("-write-mask", 1, static (context, args) => SetFromFile(context, args, read: false));
        table.List("-clip-mask", 1, static (context, args) => SetFromFile(context, args, read: false));
        table.Each("+read-mask", 0, static (image, _) => Masking.Set(image, read: true, null));
        table.Each("+write-mask", 0, static (image, _) => Masking.Set(image, read: false, null));
        table.Each("+clip-mask", 0, static (image, _) => Masking.Set(image, read: false, null));
        table.Each("+clip", 0, static (image, _) => Masking.Set(image, read: false, null));
        table.Each("-region", 1, static (image, args) => Masking.SetRegion(image, args[0]));
        table.Each("+region", 0, static (image, _) => Masking.SetRegion(image, null));
        table.Each("-clip", 0, static (image, args) => Masking.ClipPath(image, "#1", args.Settings));
        table.Each("-clip-path", 1, static (image, args) => Masking.ClipPath(image, args[0], args.Settings));
        table.Each("+clip-path", 1, static (image, args) => Masking.ClipPath(image, args[0], args.Settings));

        static void SetFromFile(PipelineContext context, OperatorArguments args, bool read)
        {
            List<Image> files = Coders.ImageFile.ReadFile(args[0], args.Settings);
            context.Settings.Session.Values["cache:" + args[0]] = files[0].Attributes.FileName;
            foreach (Image image in context.Images) Masking.Set(image, read, Masking.FromImage(image, files[0]));
            foreach (Image file in files) file.Dispose();
        }
    }
}

/// <summary>Sets and removes the masks of an image (SetImageMask(), SetImageRegionMask() and ClipImagePath()).</summary>
internal static class Masking
{
    /// <summary>Sets a mask. Null removes it, and with a write mask the composite mask as well.</summary>
    public static void Set(Image image, bool read, float[]? mask)
    {
        PixelMasks masks = Current(image);
        image.Masks = read ? masks with { Read = mask, Active = mask is not null }
            : masks with { Write = mask, Composite = mask is null ? null : masks.Composite, Active = mask is not null };
    }

    /// <summary>The intensities of a picture; 0 where it does not reach.</summary>
    public static float[] FromImage(Image image, Image picture)
    {
        float[] mask = new float[image.Width * image.Height];
        double[] row = ArrayPool<double>.Shared.Rent(picture.Width);
        try
        {
            int width = Math.Min(image.Width, picture.Width);
            for (int y = 0; y < Math.Min(image.Height, picture.Height); y++)
            {
                FilterIntensity.Row(picture, y, row.AsSpan(0, picture.Width));
                for (int x = 0; x < width; x++) mask[y * image.Width + x] = Quantum.FromDouble(row[x]);
            }
        }
        finally { ArrayPool<double>.Shared.Return(row); }
        return mask;
    }

    /// <summary>Protects all but a rectangle; null removes the write mask and leaves a composite mask stored.</summary>
    public static void SetRegion(Image image, string? geometry)
    {
        PixelMasks masks = Current(image);
        if (geometry is null)
        {
            image.Masks = masks with { Write = null, Active = false };
            return;
        }
        ImageGeometry.ParseGravity(image, geometry, out Rect r);
        float[] mask = new float[image.Width * image.Height];
        mask.AsSpan().Fill(Quantum.Range);
        int left = Math.Clamp(r.X, 0, image.Width), right = (int)Math.Clamp((long)r.X + r.Width, left, image.Width);
        int bottom = (int)Math.Clamp((long)r.Y + r.Height, 0, image.Height);
        for (int y = Math.Clamp(r.Y, 0, image.Height); y < bottom; y++) mask.AsSpan(y * image.Width + left, right - left).Clear();
        image.Masks = masks with { Write = mask, Active = true };
    }

    /// <summary>ClipImagePath(). The clipping paths of a Photoshop profile are not read yet.</summary>
    public static void ClipPath(Image image, string name, MagickSettings settings)
    {
        string why = image.Attributes.Profiles.TryGetValue("8bim", out byte[]? profile) && HasPath(profile) ? "clip paths of a profile are not supported" : "no clip path defined";
        settings.Session.Error($"{why} `{image.Attributes.FileName}'");
    }

    /// <summary>Whether resources 2000 to 2998, which hold paths, occur in a profile.</summary>
    private static bool HasPath(ReadOnlySpan<byte> profile)
    {
        while (profile.IndexOf("8BIM"u8) is >= 0 and int at && at + 6 <= profile.Length)
        {
            if ((profile[at + 4] << 8 | profile[at + 5]) is >= 2000 and <= 2998) return true;
            profile = profile[(at + 4)..];
        }
        return false;
    }

    private static PixelMasks Current(Image image) => image.Masks ?? new(image.Width, image.Height, null, null, null, false);
}
