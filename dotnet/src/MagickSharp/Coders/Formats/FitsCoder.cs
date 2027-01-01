using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Formats;

/// <summary>FITS, the Flexible Image Transport System (coders/fits.c): 80-character records in 2880-byte blocks, rows bottom-up.</summary>
internal sealed class FitsCoder : IImageCoder
{
    private const int BlockSize = 2880, RecordSize = 80;

    public IReadOnlyList<string> Formats { get; } = ["FITS", "FTS"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 6 && (Ascii.EqualsIgnoreCase(h[..3], "IT0"u8) || Ascii.EqualsIgnoreCase(h[..6], "SIMPLE"u8));

    /// <summary>What the headers said so far. Later headers of a file only change what they mention.</summary>
    private sealed class Header
    {
        public bool Simple, LittleEndian;
        public long BitsPerPixel = 8, Axes, Columns = 1, Rows = 1, Planes = 1;
        public double Min, Max, Zero, Scale = 1;
        public Dictionary<string, string> Properties = [];

        /// <summary>Reads records up to END and the padding after it.</summary>
        public void Read(ref ByteReader r)
        {
            string? comment = null;
            do
            {
                if (r.AtEnd) throw CoderSupport.Truncated();
                while (true)
                {
                    string record = CoderSupport.Latin1(r.Take(RecordSize)), value = record[8..];
                    if (value.IndexOf('\0') is >= 0 and int zero) value = value[..zero];
                    int n = 0;
                    while (n < 8 && !char.IsWhiteSpace(record[n]) && record[n] != 0) n++;
                    string key = record[..n].ToLowerInvariant();
                    if (value.StartsWith('=')) value = value.Length > 2 ? value[2..].TrimStart() : "";
                    if (key == "end") break;
                    switch (key)
                    {
                        case "simple": Simple = value.StartsWith('T') || value.StartsWith('t'); break;
                        case "bitpix": BitsPerPixel = FormatSupport.Integer(value); break;
                        case "naxis": Axes = FormatSupport.Integer(value); break;
                        case "naxis1": Columns = FormatSupport.Integer(value); break;
                        case "naxis2": Rows = FormatSupport.Integer(value); break;
                        case "naxis3": Planes = FormatSupport.Integer(value); break;
                        case "datamax": Max = FormatSupport.Real(value); break;
                        case "datamin": Min = FormatSupport.Real(value); break;
                        case "bzero": Zero = FormatSupport.Real(value); break;
                        case "bscale": Scale = FormatSupport.Real(value); break;
                        case "comment": if (comment is null || comment.Length < 1 << 20) comment += value; break;
                        case "xendian": LittleEndian = !value.StartsWith("big", StringComparison.OrdinalIgnoreCase); break;
                    }
                    Properties["fits:" + CoderSupport.Text(key)] = CoderSupport.Text(value);
                }
                Pad(ref r);
                if (BitsPerPixel is not (8 or 16 or 32 or 64 or -32 or -64) || Columns <= 0 || Rows <= 0 || Axes < 0 || Planes <= 0)
                    throw CoderSupport.Corrupt("improper image header");
            } while (!Simple || Axes is < 1 or > 4);
            if (comment is not null) Properties["comment"] = CoderSupport.Text(comment);
        }
    }

    private static void Pad(ref ByteReader r) => r.Position = (int)Math.Min((r.Position + BlockSize - 1L) / BlockSize * BlockSize, r.Length);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        ByteReader r = new(data.Span);
        Header h = new();
        do
        {
            h.Read(ref r);
            int bytes = (int)Math.Abs(h.BitsPerPixel) / 8;
            for (long plane = 0; plane < h.Planes; plane++)
            {
                if ((UInt128)h.Columns * (ulong)h.Rows * (ulong)bytes > (ulong)r.Remaining) throw CoderSupport.Truncated();
                Image image = frames.Add(CoderSupport.NewImage(h.Columns, h.Rows, Colorspace.Gray, false, data.Length, 1));
                image.Attributes.Depth = 8 * bytes;
                image.Attributes.Endian = h.LittleEndian ? "LSB" : "MSB";
                foreach ((string key, string value) in h.Properties) image.Attributes.Properties[key] = value;
                h.Properties.Clear();
                int total = image.Width * image.Height * bytes;
                ReadPlane(image, h, data.Slice(r.Position, total), bytes);
                r.Position += total;
            }
            Pad(ref r);
        } while (!r.AtEnd);
        return frames.Take();
    }

    private static void ReadPlane(Image image, Header h, ReadOnlyMemory<byte> data, int bytes)
    {
        int bits = (int)h.BitsPerPixel;
        bool little = h.LittleEndian;
        if (h.Min == 0 && h.Max == 0 && bits < 0)
        {
            (h.Min, h.Max) = (double.PositiveInfinity, double.NegativeInfinity);
            for (ReadOnlySpan<byte> s = data.Span; s.Length > 0; s = s[bytes..])
            {
                double v = Value(s, bits, little);
                if (v < h.Min) h.Min = v;
                if (v > h.Max) h.Max = v;
            }
        }
        // The original converts 2^64-1 to a signed number.
        else if (bits > 0) h.Max = bits == 64 ? -1 : Math.Pow(2, bits) - 1;
        double min = h.Min, zero = h.Zero, slope = h.Scale, scale = Quantum.Range * Quantum.SafeReciprocal(h.Max - min);
        // The original means to turn signed into unsigned samples, but flips a bit of the converted number instead. That is
        // far below the precision of a sample, except in little-endian 64-bit files, where it is the sign.
        long flip = bytes == 1 ? 0 : little ? 0x80L << (8 * bytes - 8) : 0x80;
        RowParallel.ForRange(image.Height, 4L * image.Stride, (from, to) =>
        {
            int row = image.Width * bytes;
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = data.Span.Slice((image.Height - 1 - y) * row, row);
                Span<float> t = image.MutableRow(y);
                for (; t.Length > 0 && s.Length > 0; t = t[1..], s = s[bytes..])
                    t[0] = (float)(scale * Math.FusedMultiplyAdd(slope, BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(Value(s, bits, little)) ^ flip) - min, zero));
            }
        });
    }

    private static double Value(ReadOnlySpan<byte> s, int bits, bool little) => bits switch
    {
        8 => s[0],
        16 => little ? BinaryPrimitives.ReadInt16LittleEndian(s) : BinaryPrimitives.ReadInt16BigEndian(s),
        32 => little ? BinaryPrimitives.ReadInt32LittleEndian(s) : BinaryPrimitives.ReadInt32BigEndian(s),
        64 => little ? BinaryPrimitives.ReadInt64LittleEndian(s) : BinaryPrimitives.ReadInt64BigEndian(s),
        -32 => little ? BinaryPrimitives.ReadSingleLittleEndian(s) : BinaryPrimitives.ReadSingleBigEndian(s),
        _ => little ? BinaryPrimitives.ReadDoubleLittleEndian(s) : BinaryPrimitives.ReadDoubleBigEndian(s),
    };

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            using Image image = CoderSupport.ToRgbCompatible(source);
            int depth = image.Attributes.Depth switch { <= 8 => 8, <= 16 => 16, <= 32 => 32, _ => 64 };
            // The format has no floating-point numbers of 16 bits.
            QuantumFormat samples = new(settings, depth, true, depth > 16 ? null : false);
            // Integers of 64 bits are not read back right, neither by the original nor here.
            if (!samples.IsFloat) samples = new(settings, depth = Math.Min(depth, 32), true, false);
            int bytes = depth / 8;
            bool gray = CoderSupport.IdentifyGray(image) != GrayKind.Color;
            double range = Math.Pow(2, depth) - 1;
            StringBuilder b = new();
            void Record(string text) => b.Append(text.PadRight(RecordSize));
            void Integer(string key, long value) => Record($"{key,-8}=           {value,10}");
            void Number(string key, double value) => Record(string.Create(CultureInfo.InvariantCulture, $"{key,-8}=         {value:0.000000E+00}"));
            Record("SIMPLE  =                    T");
            Integer("BITPIX", samples.IsFloat ? -depth : depth);
            Integer("NAXIS", gray ? 2 : 3);
            Integer("NAXIS1", image.Width);
            Integer("NAXIS2", image.Height);
            if (!gray) Integer("NAXIS3", 3);
            Number("BSCALE", 1);
            // The original describes integers here even when it writes floating-point numbers, so that nothing can read them.
            Number("BZERO", depth > 8 && !samples.IsFloat ? (range + 1) / 2 : 0);
            Number("DATAMAX", samples.IsFloat ? samples.White : range);
            Number("DATAMIN", samples.IsFloat ? samples.Black : 0);
            Record("HISTORY https://imagemagick.org");
            Record("END");
            output.Write(b.ToString().PadRight(BlockSize));

            int row = CoderSupport.Size((long)image.Width * bytes), plane = CoderSupport.Size((long)row * image.Height);
            for (int channel = 0; channel < (gray ? 1 : 3); channel++)
            {
                Memory<byte> target = output.GetMemory(plane)[..plane];
                RowParallel.ForRange(image.Height, 2L * image.Stride, (from, to) =>
                {
                    float[] rented = ArrayPool<float>.Shared.Rent(image.Width);
                    Span<float> plain = rented.AsSpan(0, image.Width);
                    for (int y = from; y < to; y++)
                    {
                        Span<byte> t = target.Span.Slice((image.Height - 1 - y) * row, row);
                        if (gray) SampleConversion.SelectChannels(image, y, plain, SampleLayout.Gray);
                        else Planes.Extract(image.Row(y), plain, channel, image.Channels);
                        if (gray && samples.IsMinWhite) QuantumFormat.Invert(plain, 1);
                        samples.Pack(plain, t);
                        if (bytes > 1 && !samples.IsFloat) for (int i = 0; i < t.Length; i += bytes) t[i] ^= 0x80;
                    }
                    ArrayPool<float>.Shared.Return(rented);
                });
                output.Advance(plane);
            }
            int rest = (int)((long)plane * (gray ? 1 : 3) % BlockSize);
            if (rest > 0)
            {
                Span<byte> zeros = output.GetSpan(BlockSize - rest)[..(BlockSize - rest)];
                zeros.Clear();
                output.Advance(zeros.Length);
            }
        }
    }
}
