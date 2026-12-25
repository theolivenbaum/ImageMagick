using System.Globalization;
using System.Buffers;
using System.Buffers.Binary;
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
            byte[] bytes = ArrayPool<byte>.Shared.Rent(i.Stride * sizeof(float));
            for (int y = 0; y < i.Height; y++)
            {
                ToBytes(i.Row(y), bytes);
                f.Write(bytes, 0, i.Stride * sizeof(float));
            }
            ArrayPool<byte>.Shared.Return(bytes);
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
            byte[] bytes = ArrayPool<byte>.Shared.Rent(image.Stride * sizeof(float));
            for (int y = 0; y < image.Height; y++)
            {
                f.ReadExactly(bytes, 0, image.Stride * sizeof(float));
                Span<float> row = image.MutableRow(y);
                for (int x = 0; x < row.Length; x++)
                    row[x] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(x * sizeof(float)));
            }
            ArrayPool<byte>.Shared.Return(bytes);
            images.Add(image);
        }
        return images;
    }

    /// <summary>Little-endian bytes of the samples.</summary>
    public static void ToBytes(ReadOnlySpan<float> samples, Span<byte> bytes)
    {
        for (int x = 0; x < samples.Length; x++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes[(x * sizeof(float))..], samples[x]);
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
