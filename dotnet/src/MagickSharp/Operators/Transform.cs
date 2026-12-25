namespace MagickSharp.Operators;

/// <summary>Port of the pixel-moving parts of MagickCore/transform.c.</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterTransform(OperatorTable table)
    {
        table.Each("-flip", 0, static (image, _) => Transform.Flip(image));
    }
}

public static class Transform
{
    /// <summary>FlipImage(): mirrors rows vertically.</summary>
    public static void Flip(Image image)
    {
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) image.Row(image.Height - 1 - y).CopyTo(result.MutableRow(y));
        });
        image.ReplacePixels(result);
        Rect page = image.Attributes.Page;
        if (page.Height != 0) page.Y = page.Height - image.Height - page.Y;
        image.Attributes.Page = page;
    }
}
