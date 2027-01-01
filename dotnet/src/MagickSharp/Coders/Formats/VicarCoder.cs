using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Formats;

/// <summary>VICAR, the raster format of JPL's image processing system (coders/vicar.c): keyword=value labels, then gray samples.</summary>
internal sealed class VicarCoder : IImageCoder
{
    private const int LabelSize = 4096;

    public IReadOnlyList<string> Formats { get; } = ["VICAR"];
    public bool CanWrite => true;

    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 14 && (Ascii.EqualsIgnoreCase(h[..7], "LBLSIZE"u8)
        || Ascii.EqualsIgnoreCase(h[..6], "NJPL1I"u8) || Ascii.EqualsIgnoreCase(h[..14], "PDS_VERSION_ID"u8));

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        Dictionary<string, string> labels = [];
        long width = 0, height = 0;
        int at = ReadLabels(data.Span, labels, ref width, ref height);
        string type = labels.GetValueOrDefault("vicar:format", "byte").ToLowerInvariant();
        int depth = type switch { "byte" => 8, "half" => 16, "full" or "real" => 32, "doub" => 64, _ => throw new MagickException($"image type not supported '{type}'") };
        int row = CoderSupport.Size(Math.Min(width, int.MaxValue / 8) * depth / 8);
        if ((Int128)row * height > data.Length - at) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, Colorspace.Gray, false, data.Length, 1);
        foreach ((string key, string value) in labels) image.Attributes.Properties[key] = value;
        image.Attributes.Depth = depth;
        ReadOnlyMemory<byte> source = data[at..];
        bool big = type is "half" or "full" ? !IsValue("vicar:intfmt", "low") : !IsValue("vicar:realfmt", "rieee");
        SamplePacker packer = new(depth, SamplePacking.Stream, big);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = source.Span.Slice(y * row, row);
                Span<float> t = image.MutableRow(y);
                if (type == "real") SampleConversion.FromSingle(s, t, big);
                else if (type == "doub")
                    for (; t.Length > 0; t = t[1..], s = s[8..])
                        t[0] = Quantum.FromDouble((big ? BinaryPrimitives.ReadDoubleBigEndian(s) : BinaryPrimitives.ReadDoubleLittleEndian(s)) * Quantum.Range);
                else packer.Unpack(s, t);
            }
        });
        return [image];

        bool IsValue(string key, string value) => labels.TryGetValue(key, out string? v) && v.Equals(value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads labels until the image size is known; returns the position of the pixels.</summary>
    private static int ReadLabels(ReadOnlySpan<byte> s, Dictionary<string, string> labels, ref long width, ref long height)
    {
        ByteReader r = new(s);
        long length = 0;
        StringBuilder text = new();
        int c = r.TryByte();
        while (c is > ' ' and < 127 && (width == 0 || height == 0))
        {
            if (!char.IsAsciiLetterOrDigit((char)c)) c = r.TryByte();
            else
            {
                int offset = r.Position - 1;
                text.Clear();
                do { Append(text, c); c = r.TryByte(); } while (c >= 0 && (char.IsAsciiLetterOrDigit((char)c) || c == '_'));
                string key = text.ToString();
                bool hasValue = false;
                for (; IsSpace(c) || c == '='; c = r.TryByte()) hasValue |= c == '=';
                if (!hasValue || c < 0) continue;
                text.Clear();
                if (c is '\'' or '"' or '(')
                {
                    int end = c == '(' ? ')' : c;
                    for (c = r.TryByte(); c != end && c >= 0; c = r.TryByte()) Append(text, c);
                }
                else for (; c >= 0 && char.IsAsciiLetterOrDigit((char)c); c = r.TryByte()) Append(text, c);
                string value = text.ToString(), name = key.ToUpperInvariant();
                labels["vicar:" + key.ToLowerInvariant()] = CoderSupport.Text(value);
                if (name == "END") break;
                long number = Math.Max(FormatSupport.Integer(value), 0);
                switch (name)
                {
                    case "LABEL_RECORDS": length = Math.Min(length, int.MaxValue) * Math.Min(number, int.MaxValue); break;
                    case "LBLSIZE": length = Math.Min(number, int.MaxValue) + offset; break;
                    case "LINES" or "NL": height = number; break;
                    case "NS": width = number; break;
                }
            }
            while (IsSpace(c)) c = r.TryByte();
        }
        return (int)Math.Clamp(length, r.Position, s.Length);

        static bool IsSpace(int c) => c is ' ' or (>= 9 and <= 13);
        static void Append(StringBuilder b, int c) { if (b.Length < LabelSize - 1) b.Append((char)c); }
    }

    /// <remarks>The original swaps NL and NS, so that only its square images can be read back; ours are right.</remarks>
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        output.Write(string.Create(CultureInfo.InvariantCulture, $"LBLSIZE={LabelSize} FORMAT='BYTE' TYPE='IMAGE' BUFSIZE=20000 DIM=2 EOL=0 "
            + $"RECSIZE={image.Width} ORG='BSQ' NL={image.Height} NS={image.Width} NB=1 N1=0 N2=0 N3=0 N4=0 NBB=0 NLB=0 TASK='ImageMagick'").PadRight(LabelSize));
        CoderSupport.PackRows(image, output, image.Width, SampleLayout.Gray, SampleFormat.UInt8);
    }
}
