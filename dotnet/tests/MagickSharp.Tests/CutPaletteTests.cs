using Xunit;
using MagickSharp.Coders;
using MagickSharp.Harness;

namespace MagickSharp.Tests;

/// <summary>The palette of a CUT file is a second file, which the tests of the other coders do not reach.</summary>
public sealed class CutPaletteTests
{
    [Fact]
    public void DamagedPalettesOnlyThrowMagickException()
    {
        string folder = Directory.CreateTempSubdirectory("cut").FullName, data = Path.Combine(Paths.Repository, "dotnet/tests/data/cut");
        try
        {
            string picture = Path.Combine(folder, "a.cut"), palette = Path.Combine(folder, "a.PAL");
            File.Copy(Path.Combine(data, "upper.cut"), picture);
            byte[] good = File.ReadAllBytes(Path.Combine(data, "upper.PAL"));
            Random random = new(1);
            for (int i = 0; i < 400; i++)
            {
                byte[] bad = i < 60 ? good[..i] : i < 100 ? good[..random.Next(good.Length)] : (byte[])good.Clone();
                if (i >= 100) for (int k = random.Next(1, 6); k > 0; k--) bad[2 + random.Next(60)] = (byte)random.Next(256);
                File.WriteAllBytes(palette, bad);
                try { foreach (Image image in ImageFile.ReadFile(picture)) image.Dispose(); }
                catch (MagickException) { }
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
