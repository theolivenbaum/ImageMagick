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
        table.Each("-clip", 0, static (image, args) => Masking.ClipPath(image, "#1", inside: true, args.Settings));
        table.Each("-clip-path", 1, static (image, args) => Masking.ClipPath(image, args[0], inside: true, args.Settings));
        table.Each("+clip-path", 1, static (image, args) => Masking.ClipPath(image, args[0], inside: false, args.Settings));

        static void SetFromFile(PipelineContext context, OperatorArguments args, bool read)
        {
            List<Image> files = Coders.ImageFile.ReadFile(args[0], args.Settings);
            context.Settings.Session.SetValue("cache:" + args[0], files[0].Attributes.FileName);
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
        Assign(image, read ? masks with { Read = mask, Active = mask is not null }
            : masks with { Write = mask, Composite = mask is null ? null : masks.Composite, Active = mask is not null });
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
            Assign(image, masks with { Write = null, Active = false });
            return;
        }
        if (Geometry.Parse(geometry, out _) == GeometryFlags.None) throw new MagickException($"invalid argument for option '-region': {geometry}");
        ImageGeometry.ParseGravity(image, geometry, out Rect r);
        float[] mask = new float[image.Width * image.Height];
        mask.AsSpan().Fill(Quantum.Range);
        int left = Math.Clamp(r.X, 0, image.Width), right = (int)Math.Clamp((long)r.X + r.Width, left, image.Width);
        int bottom = (int)Math.Clamp((long)r.Y + r.Height, 0, image.Height);
        for (int y = Math.Clamp(r.Y, 0, image.Height); y < bottom; y++) mask.AsSpan(y * image.Width + left, right - left).Clear();
        Assign(image, masks with { Write = mask, Active = true });
    }

    private static void Assign(Image image, PixelMasks masks)
    {
        // Another number of channels makes the original lay out the pixels anew, which forgets the type. The values of a new
        // mask are written like pixels.
        if (masks.Count != Current(image).Count) image.Attributes.Type = ImageType.Undefined;
        image.Masks = masks;
        if (masks.Active) image.IsTainted = true;
    }

    /// <summary>ClipImagePath(): only the inside of a path of the Photoshop profile can be written, or else only the outside.</summary>
    public static void ClipPath(Image image, string name, bool inside, MagickSettings settings)
    {
        if (ImageProperties.Get(image, "8BIM:1999,2998:" + name) is not { } path)
        {
            settings.Session.Error($"no clip path defined '{image.Attributes.FileName}': {(settings.Session.IsOlder ? "No such file or directory" : "Success")}");
            return;
        }
        List<Image> pictures = Coders.ImageFile.Read(System.Text.Encoding.UTF8.GetBytes(path), "SVG", new());
        if (inside) ColorOperations.Negate(pictures[0], onlyGray: false);
        Set(image, read: false, FromImage(image, pictures[0]));
        foreach (Image picture in pictures) picture.Dispose();
    }

    private static PixelMasks Current(Image image) => image.Masks ?? new(image.Width, image.Height, null, null, null, false);
}
