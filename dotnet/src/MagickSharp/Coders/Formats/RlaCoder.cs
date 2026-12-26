using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>Wavefront RLA (coders/rla.c): run-length encoded channels, bottom-up. Read only.</summary>
internal sealed class RlaCoder : IImageCoder
{
    private const int HeaderSize = 740, Description = 272;

    public IReadOnlyList<string> Formats { get; } = ["RLA"];
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> s = data.Span;
        if (s.Length < HeaderSize) throw CoderSupport.Truncated();
        ByteReader r = new(s);
        r.Skip(8);
        int left = (short)r.U16BE(), right = (short)r.U16BE(), bottom = (short)r.U16BE(), top = (short)r.U16BE();
        r.Skip(4);
        int channels = (short)r.U16BE(), mattes = (short)r.U16BE();
        if (channels is < 0 or > 3 || mattes is < 0 or > 3 || right < left || top < bottom) throw CoderSupport.Corrupt("improper image header");
        if (channels == 0) channels = 3;
        channels += mattes;
        int width = right - left + 1, height = top - bottom + 1;
        r.Position = HeaderSize;
        if (4L * height > r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.sRGB, mattes > 0, data.Length, 1024);
        image.MutablePixels.Fill(Quantum.Range);
        string description = CoderSupport.Latin1(s.Slice(Description, 127));
        if (description.IndexOf('\0') is >= 0 and int end) description = description[..end];
        if (description.Length > 0) image.Attributes.Properties["comment"] = description;
        ReadOnlySpan<byte> offsets = r.Take(4 * height);
        try
        {
            for (int y = 0; y < height; y++)
            {
                int offset = BinaryPrimitives.ReadInt32BigEndian(offsets[(4 * (height - 1 - y))..]);
                if (offset < 0) throw CoderSupport.Corrupt("improper image header");
                r.Position = Math.Min(offset, s.Length);
                if (!ReadRow(ref r, image.MutableRow(y), image.Channels, width, channels)) throw CoderSupport.Truncated();
            }
        }
        catch
        {
            image.Dispose();
            throw;
        }
        return [image];
    }

    /// <summary>
    /// Channels follow each other and start where the last one stopped. A number of -n means n bytes, n means a run of n + 1.
    /// Returns false when the data ended.
    /// </summary>
    private static bool ReadRow(ref ByteReader r, Span<float> row, int n, int width, int channels)
    {
        long x = 0;
        bool complete = true;
        for (int channel = 0; channel < channels; channel++)
        {
            if (r.Remaining < 2) return false;
            int length = (short)r.U16BE(), c = Math.Min(channel, 3);
            while (length > 0)
            {
                int code = r.TryByte();
                if (--length == 0) break;
                int value = 0;
                for (int i = 0, run = code < 0 ? 1 : code > 127 ? 256 - code : code + 1; i < run; i++, x++)
                {
                    if (i == 0 || code > 127)
                    {
                        value = r.TryByte();
                        length--;
                        if (value < 0) complete = false;
                    }
                    row[(int)(x % width) * n + c] = Quantum.FromByte((byte)value);
                }
            }
        }
        if (x / channels > width) throw CoderSupport.Corrupt("too many pixels in a row");
        return complete;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();
}
