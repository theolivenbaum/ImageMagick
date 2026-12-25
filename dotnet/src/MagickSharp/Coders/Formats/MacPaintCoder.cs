using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>MacPaint (coders/mac.c): 576x720 bilevel, PackBits. Read only.</summary>
internal sealed class MacPaintCoder : IImageCoder
{
    private const int Width = 576, Height = 720, RowBytes = Width / 8;

    public IReadOnlyList<string> Formats { get; } = ["MAC"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s.Length < 2 || s[0] != 0) throw CoderSupport.Corrupt("not a MacPaint file");
        int header = s[1] == 0 ? 512 : 640;
        if (s.Length < header) throw CoderSupport.Truncated();
        ByteReader r = new(s[header..]);
        byte[] pixels = new byte[RowBytes * Height];
        int at = 0;
        while (at < pixels.Length && r.TryByte() is >= 0 and int code)
        {
            if (code is > 0 and < 128)
            {
                for (int i = 0; i <= code && at < pixels.Length; i++) pixels[at++] = (byte)~r.TryByte();
                continue;
            }
            int run = code == 0 ? 1 : 257 - code;
            byte value = (byte)~r.TryByte();
            for (; run > 0 && at < pixels.Length; run--)
            {
                pixels[at++] = value;
                // The original overwrites the value when a row is full, so that a run turns black in the next one.
                if (at % RowBytes == 0) value = 0;
            }
        }
        // A row that ends early is not stored.
        pixels.AsSpan(at / RowBytes * RowBytes).Clear();
        Image image = FormatSupport.ReadBilevel(pixels, Width, Height, RowBytes, Quantum.Range, lsbFirst: false);
        image.Attributes.Depth = 1;
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
