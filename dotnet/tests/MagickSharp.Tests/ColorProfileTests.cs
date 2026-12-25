using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Damaged ICC profiles must fail cleanly. The conversions themselves are validated by the cases in profile.txt.</summary>
public class ColorProfileTests
{
    [Fact]
    public void DamagedProfilesThrowOnlyMagickExceptions()
    {
        string folder = Path.Combine(Paths.Root, "tests", "profiles");
        byte[] good = File.ReadAllBytes(Path.Combine(folder, "gamma-v2.icc"));
        Random random = new(1);
        int converted = 0, rejected = 0;
        foreach (string file in Directory.GetFiles(folder, "*.icc").Append(Path.Combine(Paths.Repository, "config", "sRGB.icm")))
        {
            byte[] original = File.ReadAllBytes(file);
            for (int i = 0; i < 150; i++)
            {
                byte[] data = original.AsSpan(0, i % 5 == 0 ? random.Next(original.Length) : original.Length).ToArray();
                // The header, the tag table and the starts of the tags hold all sizes and offsets.
                for (int k = random.Next(1, 6); k > 0 && data.Length > 0; k--) data[random.Next(Math.Min(data.Length, 700))] = (byte)random.Next(256);
                using Image image = TestImages.Generate("photo:20x3:rgb");
                try
                {
                    ColorProfiles.Apply(image, "icc", good);
                    ColorProfiles.Apply(image, "icc", data);
                    ColorProfiles.Apply(image, "icc", good);
                    converted++;
                }
                catch (MagickException) { rejected++; }
            }
        }
        Assert.True(converted > 100 && rejected > 100, $"{converted} converted, {rejected} rejected");
    }
}
