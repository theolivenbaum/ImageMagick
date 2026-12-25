using System.Buffers;
using System.Text;

namespace MagickSharp.Coders.Formats;

/// <summary>Brother embroidery files (coders/pes.c). The stitches become SVG paths, which the SVG reader draws.</summary>
internal sealed class PesCoder : IImageCoder
{
    /// <summary>The threads; all further ones are black.</summary>
    private static ReadOnlySpan<int> Threads =>
    [
        0x000000, 0x0e1f7c, 0x0a55a3, 0x308777, 0x4b6baf, 0xed171f, 0xd15c00, 0x913697, 0xe49acb, 0x915fac, 0x9dd67d, 0xe8a900, 0xfeba35,
        0xffff00, 0x70bc1f, 0xc09400, 0xa8a8a8, 0x7b6f00, 0xffffb3, 0x4f5556, 0x000000, 0x0b3d91, 0x770176, 0x293133, 0x2a1301, 0xf64a8a,
        0xb27624, 0xfcbbc4, 0xfe370f, 0xf0f0f0, 0x6a1c8a, 0xa8ddc4, 0x2584bb, 0xfeb343, 0xfff08d, 0xd0a660, 0xd15400, 0x66ba49, 0x134a46,
        0x878787, 0xd8cac6, 0x435607, 0xfee3c5, 0xf993bc, 0x003822, 0xb2afd4, 0x686ab0, 0xefe3b9, 0xf73866, 0xb54c64, 0x132b1a, 0xc70155,
        0xfe9e32, 0xa8deeb, 0x00671a, 0x4e2990, 0x2f7e20, 0xfdd9de, 0xffd911, 0x095ba6, 0xf0f970, 0xe3f35b, 0xffc864, 0xffc896, 0xffc8c8,
    ];

    public IReadOnlyList<string> Formats { get; } = ["PES"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("#PES"u8);

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format '{format}'");

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> file = data.Span;
        if (file.Length < 12 || !Matches(file)) throw CoderSupport.Corrupt("improper image header");
        ByteReader r = new(file) { Position = 8 };
        int offset = r.I32LE();
        if (offset < 12 || offset > file.Length) throw CoderSupport.Corrupt("improper image header");
        r.Skip(offset + 36);
        int colors = r.Byte() + 1;
        byte[] threads = new byte[257];
        r.Take(colors).CopyTo(threads);
        r.Skip(532 - colors - 21);

        List<(int X, int Y)> stitches = [];
        // Where each block starts; the last entry is the end.
        List<int> blocks = [0];
        int x = 0, y = 0, left = 0, top = 0, right = 0, bottom = 0;
        while (r.TryByte() is >= 0 and int dx && r.TryByte() is >= 0 and int dy && (dx, dy) != (255, 0))
        {
            if ((dx, dy) == (254, 176))
            {
                if (blocks.Count >= 255) throw CoderSupport.Corrupt("too many blocks");
                blocks.Add(stitches.Count);
                r.TryByte();
                continue;
            }
            // 7 bits, or 12 bits after a flag.
            if ((dx & 0x80) == 0) dx = dx << 25 >> 25;
            else
            {
                dx = (dx << 8 | dy) << 20 >> 20;
                dy = r.TryByte();
                if (dy < 0) break;
            }
            if ((dy & 0x80) == 0) dy = dy << 25 >> 25;
            else
            {
                int low = r.TryByte();
                if (low < 0) break;
                dy = (dy << 8 | low) << 20 >> 20;
            }
            (x, y) = (x + dx, y + dy);
            if (stitches.Count == 0) (left, right, top, bottom) = (x, x, y, y);
            else (left, right, top, bottom) = (Math.Min(left, x), Math.Max(right, x), Math.Min(top, y), Math.Max(bottom, y));
            stitches.Add((x, y));
        }
        if (stitches.Count == 0) throw CoderSupport.Corrupt("improper image header");
        blocks.Add(stitches.Count);
        if (left == right || top == bottom) throw new MagickException("negative or zero image size");

        StringBuilder svg = new($"<?xml version=\"1.0\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" baseProfile=\"full\" width=\"{Text(right - left)}\" height=\"{Text(bottom - top)}\">\n");
        for (int i = 0; i + 1 < blocks.Count; i++)
        {
            if (blocks[i + 1] <= blocks[i]) continue;
            int thread = threads[i] < Threads.Length ? Threads[threads[i]] : 0;
            svg.Append($"  <path stroke=\"#{thread:x6}\" fill=\"none\" d=\"M");
            for (int k = blocks[i]; k < blocks[i + 1]; k++)
                svg.Append(k == blocks[i] ? " " : " L ").Append(Text(stitches[k].X - left)).Append(' ').Append(Text(stitches[k].Y - top));
            svg.Append("\"/>\n");
        }
        svg.Append("</svg>\n");
        List<Image> images = ImageFile.Find("SVG")!.Read(Encoding.ASCII.GetBytes(svg.ToString()), "SVG", settings);
        foreach (Image image in images) image.Attributes.Format = "PES";
        return images;
    }

    private static string Text(int value) => CFormat.G(value, 6);
}
