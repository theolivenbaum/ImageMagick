namespace MagickSharp.Operators;

/// <summary>Rotation, shearing and deskewing (MagickCore/shear.c, and RotateImage() from distort.c).</summary>
internal static partial class BuiltinOperators
{
    static partial void RegisterShear(OperatorTable table)
    {
        table.Each("-rotate", 1, static (image, args) =>
        {
            GeometryFlags flags = Geometry.Parse(args[0], out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) == 0) throw new MagickException($"invalid argument '{args[0]}' for -rotate");
            if ((flags & GeometryFlags.Greater) != 0 && image.Width <= image.Height) return;
            if ((flags & GeometryFlags.Less) != 0 && image.Width >= image.Height) return;
            Shear.Rotate(image, g.Rho);
        });
    }
}

public static class Shear
{
    /// <summary>RotateImage(): clockwise, in degrees. The canvas grows, filled with the background colour.</summary>
    public static void Rotate(Image image, double degrees)
    {
        double angle = degrees % 360.0;
        while (angle < -45.0) angle += 360.0;
        int rotations = 0;
        for (; angle > 45.0; rotations++) angle -= 90.0;
        double radians = angle * Math.PI / 180.0;
        if (Math.Abs(Math.Tan(radians / 2.0)) < Quantum.Epsilon && Math.Abs(Math.Sin(radians)) < Quantum.Epsilon)
        {
            Transform.RotateQuarterTurns(image, rotations);
            return;
        }
        throw new NotSupportedException("-rotate by arbitrary angles");
    }
}
