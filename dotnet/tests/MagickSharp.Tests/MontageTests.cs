using System.Diagnostics;
using MagickSharp.Coders;
using MagickSharp.Harness;
using MagickSharp.Operators;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>Compares <see cref="Montage"/> with the original "magick montage", which the oracle program cannot run.</summary>
public class MontageTests
{
    private const string Font = "-font {repo}/PerlMagick/t/Generic.ttf ";
    private const string Mixed = "photo:61x43:rgb flat:30x50:rgba noise:40x40:gray photo:90x20:cmyk photo:13x17:graya";

    /// <summary>Test images by specification, then the arguments; "%i" stands for all images.</summary>
    public static TheoryData<string, string> Montages() => new()
    {
        { "photo:61x43:rgb", "%i" },
        { "photo:161x143:rgb", "%i" },
        { Mixed, "%i" },
        { Mixed, "%i -geometry 60x40+2+1" },
        { Mixed, "%i -geometry 60x40!+2+1" },
        { Mixed, "%i -geometry 60x40>+0+7" },
        { Mixed, "%i -geometry 50%+2+1" },
        { Mixed, "%i -geometry +3+5" },
        { Mixed, "%i -geometry +0+0 -tile 2x" },
        { Mixed, "%i +geometry" },
        { Mixed, "%i -geometry 40x" },
        { Mixed, "%i -geometry 50x50+1+1 -tile x1" },
        { Mixed, "%i -geometry 50x50+1+1 -tile 2x2" },
        { Mixed, "%i -geometry 50x50+1+1 -tile 4x4" },
        { Mixed, "%i -geometry 50x50+1+1 -tile 2x2+7+9" },
        { Mixed, "%i -geometry 50x50+1+1 -tile 1x1" },
        { Mixed, "%i -mode concatenate" },
        { Mixed, "%i -mode concatenate -tile x1" },
        { Mixed, "%i -mode concatenate -tile 2x2" },
        { Mixed, "%i -mode frame" },
        { Mixed, "%i -mode frame -mode unframe" },
        { Mixed, "%i -mode frame -geometry 50x50+2+2 -background gray" },
        { Mixed, "%i -frame 7 -geometry 50x51+2+2" },
        { Mixed, "%i -frame 9x5+2+1 -mattecolor blue -bordercolor #ff000080 -geometry 53x50+2+2" },
        { Mixed, "%i -frame 1 -geometry 50x51+2+2" },
        { Mixed, "%i -shadow -geometry 50x50+5+5" },
        { Mixed, "%i -shadow -background #336699 -geometry 50x50+5+5" },
        { Mixed, "%i -border 3 -bordercolor red -geometry 50x50+5+5" },
        { Mixed, "%i -borderwidth 3 -shadow -geometry 50x50+5+5" },
        { Mixed, "%i -background none -geometry 50x50+5+5" },
        { Mixed, "%i -background #ff800080 -geometry 50x50+5+5" },
        { Mixed, "%i -gravity NorthEast -geometry 70x60+5+5" },
        { Mixed, "%i -gravity South -border 2 -geometry 70x60+5+5" },
        { Mixed, "%i +gravity -geometry 70x60+5+5" },
        { Mixed, "%i -compose Multiply -background yellow -geometry 70x60+5+5" },
        { Mixed, "%i -compose DstOut -frame 5 -geometry 70x60+5+5" },
        { Mixed, "%i -texture {repo}/PerlMagick/t/MasterImage_70x46.ppm -geometry 70x60+15+5" },
        { Mixed, "%i -texture {repo}/PerlMagick/t/MasterImage_70x46.ppm -background none -geometry 70x60+15+5" },
        { Mixed, "%i -resize 50% -filter Box -geometry 30x30+1+1" },
        { "photo:61x43:rgb flat:30x50:rgba", "( %i -border 4 -rotate 90 ) null: %i -geometry 60x60+2+2" },
        { "photo:61x43:rgb flat:30x50:rgba", "null: -resize 50% %i -resize 80% -geometry +2+2" },
        { "photo:61x43:rgb flat:30x50:rgba", "-resize 50% %i ( %i -border 2 -resize 70% ) -reverse %i -geometry +2+2" },
        { "photo:61x43:rgb flat:30x50:rgba", "%i ( -clone 1 -rotate 90 ) -geometry 150%" },
        { "flat:30x50:rgba", "%i -shadow -geometry +2+2" },
        { "photo:30x50:rgba", "%i -shadow -geometry +2+2" },
        { "photo:30x50:graya", "%i -shadow -geometry +2+2" },
        { "photo:30x50:gray", "%i -shadow -geometry +2+2" },
        { "photo:30x50:cmyk", "%i -shadow -geometry +2+2" },
        { "photo:61x43:rgb flat:30x50:rgba", "null: %i -frame 5 -geometry 60x60+2+2" },
        { Mixed, Font + "%i -title Holiday -geometry 60x60+5+5" },
        { Mixed, Font + "%i -title Holiday -pointsize 17 -fill blue -tile 2x2 -geometry 60x60+5+5" },
        { "photo:61x43:rgb flat:30x50:rgba", Font + "-label First %i -label 'A longer\\nsecond' %i -geometry 80x60+5+5" },
        { "photo:61x43:rgb flat:30x50:rgba", Font + "-label First %i -label 'A longer\\nsecond' %i -frame 6 -title Both -geometry 80x60+5+5" },
        { "photo:61x43:rgb flat:30x50:rgba", Font + "-label '%wx%h' %i +label %i -shadow -geometry 80x60+5+5" },
        { "photo:61x43:rgb flat:30x50:rgba", Font + "-label '%wx%h' %i -pointsize 9 -stroke red -mode concatenate" },
        { "photo:61x43:rgb flat:30x50:rgba", Font + "-label '%f %t.%e' %i -pointsize 6 -geometry 150x60+5+5 -border 2" },
    };

    [Theory]
    [MemberData(nameof(Montages))]
    public void MatchesOriginal(string images, string arguments)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Paths.Artifacts, "montage")).FullName;
        List<string> files = [];
        foreach (string spec in images.Split(' '))
        {
            string file = Path.Combine(folder, spec.Replace(':', '_') + ".miff"), temporary = Path.Combine(folder, Path.GetRandomFileName());
            using Image image = TestImages.Generate(spec);
            ImageFile.WriteFile([image], "MIFF:" + temporary);
            File.Move(temporary, file, overwrite: true);
            files.Add(file);
        }
        List<string> tokens = [];
        foreach (string t in TestCase.Tokenize(arguments.Replace("{repo}", Paths.Repository)))
        {
            if (t == "%i") tokens.AddRange(files);
            else tokens.Add(t);
        }
        string output = Path.Combine(folder, Path.GetRandomFileName() + ".miff");
        List<Image> actual = [], expected = [];
        try
        {
            using Process process = Process.Start(new ProcessStartInfo(ImageComparisonTests.Magick,
                ["montage", .. tokens, "-define", "quantum:format=floating-point", "-depth", "32", output]) { RedirectStandardError = true })!;
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(File.Exists(output), error);
            expected = ImageFile.Read(File.ReadAllBytes(output));
            actual = MontageCommand.Run([.. tokens]);
            foreach (Image image in actual) image.Attributes.Page = new(0, 0, image.Width, image.Height);
            Difference difference = Comparison.Compare(actual, expected);
            Assert.True(difference.Max <= 1.0, difference.ToString());
        }
        finally
        {
            File.Delete(output);
            foreach (Image image in (List<Image>)[.. actual, .. expected]) image.Dispose();
        }
    }
}
