using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Garmin BirdsEye JNX (coders/jnx.c): levels of JPEG tiles without their first marker. Read only.</summary>
internal sealed class JnxCoder : IImageCoder
{
    private const int MaxLevels = 20;

    public IReadOnlyList<string> Formats { get; } = ["JNX"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        int version = r.I32LE();
        if (version is not (3 or 4)) throw CoderSupport.Corrupt("improper image header");
        r.Skip(20);
        int count = r.I32LE();
        if (count is <= 0 or > MaxLevels) throw CoderSupport.Corrupt("improper image header");
        r.Skip(version > 3 ? 24 : 20);
        Span<(int Tiles, int Offset)> levels = stackalloc (int, int)[count];
        foreach (ref (int Tiles, int Offset) level in levels)
        {
            level = (r.I32LE(), r.I32LE());
            if (level.Tiles is < 0 or > 50000 || level.Offset < 0) throw CoderSupport.Corrupt("improper image header");
            r.Skip(4);
            if (version <= 3) continue;
            r.Skip(4);
            while (r.U16LE() != 0) { }
        }
        using Frames frames = new();
        long decoded = 0;
        foreach ((int tiles, int start) in levels)
        {
            r.Position = Math.Min(start, r.Length);
            for (int i = 0; i < tiles; i++)
            {
                string northeast = Corner(ref r), southwest = Corner(ref r);
                r.Skip(4);
                uint length = r.U32LE();
                int offset = r.I32LE();
                if (offset < 0 || length == 0) continue;
                if ((long)offset + length > r.Length) throw CoderSupport.Truncated();
                // Many tiles may name the same data; no useful file repeats all of it hundreds of times.
                if ((decoded += length) > 256L * data.Length) throw CoderSupport.Corrupt("too many tiles");
                byte[] jpeg = new byte[length + 2];
                (jpeg[0], jpeg[1]) = (0xff, 0xd8);
                data.Span.Slice(offset, (int)length).CopyTo(jpeg.AsSpan(2));
                foreach (Image image in ImageFile.Read(jpeg, "JPEG", settings))
                {
                    frames.Add(image);
                    image.Attributes.Depth = 8;
                    image.Attributes.Format = "JNX";
                    image.Attributes.Properties["jnx:northeast"] = northeast;
                    image.Attributes.Properties["jnx:southwest"] = southwest;
                }
            }
        }
        if (frames.Count == 0) throw CoderSupport.Corrupt("the file contains no image data");
        return frames.Take();

        static string Corner(ref ByteReader r) => $"{CFormat.G(180.0 * r.I32LE() / 0x7fffffff, 17)},{CFormat.G(180.0 * r.I32LE() / 0x7fffffff, 17)}";
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
