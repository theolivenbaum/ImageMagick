using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MagickSharp.Harness;

/// <summary>Exact float exchange format shared with tools/imref/imref.c.</summary>
public static class MsfFile
{
    public static void Write(string path, IEnumerable<Image> images)
    {
        using FileStream f = File.Create(path);
        foreach (Image i in images)
        {
            Rect p = i.Attributes.Page;
            f.Write(Encoding.ASCII.GetBytes(
                $"MSF1 {i.Width} {i.Height} {i.Colorspace} {(i.HasAlpha ? 1 : 0)} {p.Width} {p.Height} {p.X} {p.Y}\n"));
            for (int y = 0; y < i.Height; y++) f.Write(MemoryMarshal.AsBytes(i.Row(y)));
        }
    }

    public static List<Image> Read(string path)
    {
        using FileStream f = File.OpenRead(path);
        List<Image> images = [];
        while (ReadLine(f) is { } line)
        {
            string[] t = line.Split(' ');
            if (t.Length != 9 || t[0] != "MSF1") throw new InvalidDataException($"bad MSF header in {path}: {line}");
            int N(int i) => int.Parse(t[i], CultureInfo.InvariantCulture);
            Image image = new(N(1), N(2), OptionParser.Enum<Colorspace>(t[3]), t[4] == "1", clear: false);
            image.Attributes.Page = new(N(7), N(8), N(5), N(6));
            for (int y = 0; y < image.Height; y++) f.ReadExactly(MemoryMarshal.AsBytes(image.MutableRow(y)));
            images.Add(image);
        }
        return images;
    }

    private static string? ReadLine(Stream s)
    {
        StringBuilder b = new();
        for (int c; (c = s.ReadByte()) >= 0;)
        {
            if (c == '\n') return b.ToString();
            b.Append((char)c);
        }
        return null;
    }
}
