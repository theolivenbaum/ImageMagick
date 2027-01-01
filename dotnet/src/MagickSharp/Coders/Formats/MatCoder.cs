using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// MATLAB matrices (coders/mat.c), level 4 and 5: gray for two dimensions, RGB for three planes. Matrices are stored
/// column by column. Complex matrices show the imaginary part as a red or blue tint.
/// </summary>
internal sealed class MatCoder : IImageCoder
{
    private enum Cell { Int8 = 1, UInt8, Int16, UInt16, Int32, UInt32, Single, Double = 9, Int64 = 12, UInt64, Matrix, Compressed }

    private const int Complex = 8, Logical = 2;
    /// <summary>Transposing in blocks keeps both the columns of the file and the rows of the image in the cache.</summary>
    private const int Block = 32;
    /// <summary>FixSignedValues() adds QuantumRange/2+1.</summary>
    private const float SignedOffset = 32768.5f;

    public IReadOnlyList<string> Formats { get; } = ["MAT"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("MATLAB 5.0 MAT-file"u8);

    private static int BytesOf(Cell cell) => cell switch
    {
        Cell.Int8 or Cell.UInt8 => 1,
        Cell.Int16 or Cell.UInt16 => 2,
        Cell.Int32 or Cell.UInt32 or Cell.Single => 4,
        Cell.Int64 or Cell.UInt64 or Cell.Double => 8,
        _ => throw new MagickException("unsupported cell type in the matrix"),
    };

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        if (data.Length < 124) throw CoderSupport.Corrupt("improper image header");
        if (data.Span.StartsWith("MATLAB"u8)) ReadLevel5(data, frames);
        else ReadLevel4(data, frames);
        if (frames.Count == 0) throw CoderSupport.Corrupt("improper image header");
        List<Image> images = frames.Take();
        foreach (Image image in images) QuantumFormat.PolarizeGray(image, settings);
        return images;
    }

    private static uint U32(ref ByteReader r, bool big) => big ? r.U32BE() : r.U32LE();
    private static uint U16(ref ByteReader r, bool big) => big ? r.U16BE() : r.U16LE();

    // ---- level 5

    private static void ReadLevel5(ReadOnlyMemory<byte> data, Frames frames)
    {
        ReadOnlySpan<byte> file = data.Span;
        if (file.Length < 128) throw CoderSupport.Corrupt("improper image header");
        bool big = file.Slice(126, 2).SequenceEqual("MI"u8);
        if (!big && !file.Slice(126, 2).SequenceEqual("IM"u8)) throw CoderSupport.Corrupt("improper image header");
        long inflated = 0;
        for (long at = 128; at + 8 <= file.Length;)
        {
            ByteReader r = new(file) { Position = (int)at };
            Cell kind = (Cell)U32(ref r, big);
            long size = U32(ref r, big);
            if (size + at >= file.Length) throw CoderSupport.Corrupt("improper image header");
            long next = at + size + 8;
            if (kind == Cell.Matrix) ReadMatrix(data[(int)(at + 8)..], size, big, false, file.Length, (int)size, frames);
            else if (kind == Cell.Compressed)
            {
                byte[] matrix = Inflate(file.Slice((int)at + 8, (int)Math.Min(size, file.Length - at - 8)));
                if ((inflated += matrix.Length) > 1L << 30) throw new MagickException("cache resources exhausted");
                if (matrix.Length >= 4 && (Cell)(big ? BinaryPrimitives.ReadUInt32BigEndian(matrix) : BinaryPrimitives.ReadUInt32LittleEndian(matrix)) == Cell.Matrix)
                    ReadMatrix(matrix.AsMemory(4), matrix.Length, big, true, file.Length, 0, frames);
            }
            at = next;
        }
    }

    /// <summary>decompress_block(): at most 64 times the size of the input; what is damaged or longer is cut off.</summary>
    private static byte[] Inflate(ReadOnlySpan<byte> source)
    {
        long limit = Math.Min(64L * source.Length, 1 << 29);
        using PooledBufferWriter w = new();
        using ZLibDecoder decoder = new();
        while (w.WrittenCount < limit)
        {
            OperationStatus s = decoder.Decompress(source, w.GetSpan(4096), out int read, out int written);
            w.Advance(written);
            source = source[read..];
            if (s != OperationStatus.DestinationTooSmall || read + written == 0) break;
        }
        return w.WrittenSpan.ToArray();
    }

    /// <param name="element">Size of the element that holds the frames, or 0 when only one frame counts.</param>
    private static void ReadMatrix(ReadOnlyMemory<byte> data, long size, bool big, bool compressed, int fileLength, int element, Frames frames)
    {
        ByteReader r = new(data.Span);
        r.Skip(8);
        // In compressed elements the original reads one word too early: class and flags come out as 8 and 0.
        uint flags = U32(ref r, big);
        int kind = (int)(flags & 0xff);
        bool complex = (flags >> 8 & Complex) != 0, logical = (flags >> 8 & Logical) != 0;
        r.Skip(compressed ? 12 : 8);
        uint dimensions = U32(ref r, big), width = U32(ref r, big), height = U32(ref r, big), planes = 1, count = 1;
        if (dimensions is 12 or 16)
        {
            planes = U32(ref r, big);
            count = U32(ref r, big);
            if (dimensions == 12) count = 1;
            if (planes != 3 && (planes != 1 || dimensions == 12)) throw new MagickException("multidimensional matrices are not supported");
            if (count == 0) throw CoderSupport.Corrupt("improper image header");
        }
        else if (dimensions != 8) throw new MagickException("multidimensional matrices are not supported");
        r.Skip(2);
        uint name = U16(ref r, big);
        if (kind is not (4 or (>= 6 and <= 15))) throw new MagickException("unsupported cell type in the matrix");
        if (name > 4) throw CoderSupport.Corrupt("improper image header");
        if (name != 0) r.Skip(4);
        else
        {
            long length = 4 * (((long)U32(ref r, big) + 4) / 4);
            r.Position = (int)Math.Min(r.Position + length, r.Length);
        }
        Cell cell = (Cell)U32(ref r, big);
        r.Skip(4);
        for (uint i = 0; i < count; i++)
        {
            int bytes = BytesOf(cell);
            long row = (long)bytes * width;
            if (width == 0 || height == 0 || row * height > size) throw CoderSupport.Corrupt("improper image header");
            if (width > fileLength || height > fileLength || row * height * planes > r.Remaining) throw CoderSupport.Truncated();
            bool gray = dimensions == 8 && !complex;
            int w = (int)width, h = (int)height;
            Image image = frames.Add(CoderSupport.NewImage(h, w, gray ? Colorspace.Gray : Colorspace.sRGB, false, data.Length, 1));
            image.Attributes.Endian = big ? "MSB" : "LSB";
            image.Attributes.Depth = logical && bytes == 1 ? 1 : 8 * bytes;
            if (gray) image.Attributes.Type = logical && bytes == 1 ? ImageType.Bilevel : ImageType.Grayscale;
            else if (logical && bytes == 1) image.Attributes.Type = ImageType.Bilevel;
            double minimum = 0;
            if (cell is Cell.Single or Cell.Double) minimum = Limits(data.Span.Slice(r.Position, (int)(row * height)), cell, big).Min;
            int start = r.Position, size1 = (int)(row * height);
            for (int p = 0; p < planes; p++)
            {
                Store(image, data.Slice(start + p * size1, size1), w, h, cell, logical, big, minimum, Quantum.Range, planes == 3 ? p : gray ? -1 : 0, planes < 3 && !gray);
                r.Skip(size1);
            }
            if (cell is Cell.Int8 or Cell.Int16 or Cell.Int32 or Cell.Int64 && !(logical && cell == Cell.Int8)) AddOffset(image);
            if (complex && r.Remaining >= 8)
            {
                cell = (Cell)U32(ref r, big);
                r.Skip(4);
                if (cell is Cell.Single or Cell.Double)
                {
                    int part = BytesOf(cell) * w;
                    if ((long)part * h > r.Remaining) throw CoderSupport.Truncated();
                    ReadOnlySpan<byte> s = r.Take(part * h);
                    (double min, double max) = Limits(s, cell, big);
                    for (int y = 0; y < h; y++) Tint(image, s.Slice(y * part, part), y, cell, big, min, max);
                }
            }
            if (r.Position >= element) break;
        }
    }

    private static double Value(ReadOnlySpan<byte> s, Cell cell, bool big) => cell == Cell.Double
        ? big ? BinaryPrimitives.ReadDoubleBigEndian(s) : BinaryPrimitives.ReadDoubleLittleEndian(s)
        : big ? BinaryPrimitives.ReadSingleBigEndian(s) : BinaryPrimitives.ReadSingleLittleEndian(s);

    /// <summary>CalcMinMax()</summary>
    private static (double Min, double Max) Limits(ReadOnlySpan<byte> s, Cell cell, bool big)
    {
        int n = BytesOf(cell);
        double min = Value(s, cell, big), max = min;
        for (; s.Length >= n; s = s[n..])
        {
            double v = Value(s, cell, big);
            if (min > v) min = v;
            if (max < v) max = v;
        }
        return (min, max);
    }

    /// <summary>
    /// The columns of the matrix become the columns of the image; the original gets there by a rotation.
    /// </summary>
    /// <param name="channel">The channel to fill, or -1 for gray.</param>
    /// <param name="white">Fill the other channels with white: SetPixelGray() on an RGB image writes red alone.</param>
    private static void Store(Image image, ReadOnlyMemory<byte> data, int length, int columns, Cell cell, bool logical, bool big, double minimum, double scale,
        int channel, bool white)
    {
        int bytes = BytesOf(cell), n = image.Channels, first = Math.Max(channel, 0);
        logical &= bytes == 1;
        RowParallel.ForRange((length + Block - 1) / Block, 2L * Block * columns, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(Block * Block);
            ReadOnlySpan<byte> all = data.Span;
            for (int top = from * Block; top < Math.Min(to * Block, length); top += Block)
            {
                int rows = Math.Min(Block, length - top);
                if (white) for (int y = top; y < top + rows; y++) image.MutableRow(y).Fill(Quantum.Range);
                for (int left = 0; left < columns; left += Block)
                {
                    int wide = Math.Min(Block, columns - left);
                    for (int x = 0; x < wide; x++)
                        Convert(all.Slice(((left + x) * length + top) * bytes, rows * bytes), rented.AsSpan(x * Block, rows), cell, logical, big, minimum, scale);
                    for (int y = 0; y < rows; y++)
                    {
                        Span<float> t = image.MutableRow(top + y)[(left * n + first)..];
                        for (int x = 0, o = 0; x < wide; x++, o += n) t[o] = rented[x * Block + y];
                    }
                }
            }
            ArrayPool<float>.Shared.Return(rented);
        });
    }

    private static void Convert(ReadOnlySpan<byte> s, Span<float> t, Cell cell, bool logical, bool big, double minimum, double scale)
    {
        if (logical) for (int i = 0; i < t.Length; i++) t[i] = s[i] != 0 ? Quantum.Range : 0;
        else switch (cell)
        {
            case Cell.Int8 or Cell.UInt8: SampleConversion.FromBytes(s, t); break;
            case Cell.Int16 or Cell.UInt16: SampleConversion.FromUInt16(s, t, big); break;
            case Cell.Int32 or Cell.UInt32: SampleConversion.FromUInt32(s, t, big); break;
            case Cell.Int64 or Cell.UInt64:
                for (int i = 0; i < t.Length; i++, s = s[8..])
                    t[i] = (float)(Quantum.Range * ((big ? BinaryPrimitives.ReadUInt64BigEndian(s) : BinaryPrimitives.ReadUInt64LittleEndian(s)) * (1.0 / ulong.MaxValue)));
                break;
            default:
                int bytes = BytesOf(cell);
                for (int i = 0; i < t.Length; i++, s = s[bytes..]) t[i] = Quantum.FromDouble((Value(s, cell, big) - minimum) * scale);
                break;
        }
    }

    /// <summary>FixSignedValues(): red, green and blue of a gray image are the same sample, which gets the offset three times.</summary>
    private static void AddOffset(Image image)
    {
        int times = image.IsGray ? 3 : 1;
        for (int y = 0; y < image.Height; y++)
            foreach (ref float v in image.MutableRow(y)) for (int i = 0; i < times; i++) v += SignedOffset;
    }

    /// <summary>
    /// InsertComplexDoubleRow() and InsertComplexFloatRow(). They work on the image before it is turned but after it was
    /// filled from the bottom up, so the imaginary part of the first column lands in the last.
    /// </summary>
    private static void Tint(Image image, ReadOnlySpan<byte> s, int y, Cell cell, bool big, double min, double max)
    {
        if (min >= 0) min = -1;
        if (max <= 0) max = 1;
        int bytes = BytesOf(cell), g = image.IsGray ? 0 : 1, b = 2 * g, x = image.Width - 1 - y;
        for (int i = 0; i < image.Height; i++, s = s[bytes..])
        {
            double v = Value(s, cell, big);
            Span<float> q = image.MutableRow(i).Slice(x * image.Channels, image.Channels);
            if (v > 0) Shift(q, 0, g, b, v / max * ((double)Quantum.Range - q[0]), cell == Cell.Double);
            if (v < 0) Shift(q, b, g, 0, v / min * (Quantum.Range - q[b]), cell == Cell.Double);
        }

        // Moves the main channel towards white and the other two towards black by half of that.
        static void Shift(Span<float> q, int main, int green, int other, double f, bool isDouble)
        {
            if (double.IsNaN(f)) f = 0;
            q[main] = f + q[main] >= Quantum.Range ? Quantum.Range : q[main] + (float)f;
            if (isDouble)
            {
                f = q[green] - f / 2;
                float rest = f <= 0 || double.IsNaN(f) ? 0 : (float)f;
                (q[green], q[other]) = (rest, rest);
                return;
            }
            f /= 2;
            if (f < q[green])
            {
                q[other] -= (float)f;
                q[green] = q[other];
            }
            else (q[green], q[other]) = (0, 0);
        }
    }

    // ---- level 4

    private static void ReadLevel4(ReadOnlyMemory<byte> data, Frames frames)
    {
        ByteReader r = new(data.Span);
        while (r.Remaining >= 4)
        {
            // Decimal digits: byte order, 0, type of the samples, kind of matrix.
            int code = r.I32LE();
            if (code is < 0 or > 9999 || code % 10 != 0 || code / 10 % 10 != 0) break;
            // The original reads the digits from the right, so it is the hundreds that give the type.
            int type = code / 100 % 10;
            bool big = code / 1000 != 0;
            uint rows = U32(ref r, big), columns = U32(ref r, big), imaginary = U32(ref r, big), name = U32(ref r, big);
            if (imaginary > 1) break;
            if (name > 0xffff || rows == 0 || columns == 0) throw CoderSupport.Corrupt("improper image header");
            r.Skip((int)name);
            if (rows > data.Length || columns > data.Length) throw CoderSupport.Truncated();
            Cell cell = type switch { 0 => Cell.Double, 1 => Cell.Single, 2 or 3 => Cell.UInt16, _ => Cell.UInt8 };
            int bytes = BytesOf(cell);
            long size = (long)bytes * rows * columns;
            if (size * (1 + imaginary) > r.Remaining) throw CoderSupport.Truncated();
            Image image = frames.Add(CoderSupport.NewImage(columns, rows, Colorspace.Gray, false, data.Length, 1));
            image.Attributes.Depth = 8 * bytes;
            Store(image, data.Slice(r.Position, (int)size), (int)rows, (int)columns, cell, false, big, 0, 1, -1, false);
            if (type is 2 or 3) AddOffset(image);
            r.Skip((int)size);
            if (imaginary == 0) continue;
            ReadOnlySpan<byte> s = r.Take((int)size);
            // Of other types there is no meaningful tint: the original takes their samples for floats.
            if (type <= 1) for (int y = 0, part = bytes * (int)rows; y < columns; y++) Tint(image, s.Slice(y * part, part), y, cell, false, 0, 0);
        }
    }

    // ---- writing

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Span<byte> header = output.GetSpan(128)[..128];
        header.Fill((byte)' ');
        DateTime now = DateTime.UtcNow;
        string text = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"MATLAB 5.0 MAT-file, Platform: LNX86, Created on: {now:ddd MMM} {now.Day,2} {now.Hour,2}:{now.Minute,2}:{now.Second,2} {now.Year}\0");
        System.Text.Encoding.ASCII.GetBytes(text, header);
        (header[124], header[125], header[126], header[127]) = (0, 1, (byte)'I', (byte)'M');
        output.Advance(128);
        foreach (Image source in images)
        {
            using Image rgb = CoderSupport.ToRgbCompatible(source);
            bool gray = CoderSupport.IdentifyGray(rgb) != GrayKind.Color;
            using Image image = gray ? QuantumFormat.Polarize(rgb, settings) : rgb.Clone();
            int width = image.Width, height = image.Height, planes = gray ? 1 : 3, plane = CoderSupport.Size((long)width * height), size = CoderSupport.Size(3L * plane) / 3 * planes;
            int padding = (size - 1 & 7) ^ 7;
            foreach (int v in (ReadOnlySpan<int>)[(int)Cell.Matrix, size + padding + (gray ? 48 : 56), 6, 8, 6, 0, 5, gray ? 8 : 12, height, width]) output.WriteU32LE((uint)v);
            if (!gray)
            {
                output.WriteU32LE(3);
                output.WriteU32LE(0);
            }
            output.WriteU16LE(1);
            output.WriteU16LE(1);
            foreach (int v in (ReadOnlySpan<int>)['M', (int)Cell.UInt8, size]) output.WriteU32LE((uint)v);
            for (int c = 0; c < planes; c++)
            {
                Memory<byte> target = output.GetMemory(plane)[..plane];
                int channel = Math.Min(c, image.ColorChannels - 1), n = image.Channels;
                RowParallel.ForRange((width + Block - 1) / Block, 2L * Block * height, (from, to) =>
                {
                    float[] line = ArrayPool<float>.Shared.Rent(Block);
                    Span<byte> t = target.Span, packed = stackalloc byte[Block];
                    for (int left = from * Block; left < Math.Min(to * Block, width); left += Block)
                    {
                        int wide = Math.Min(Block, width - left);
                        for (int y = 0; y < height; y++)
                        {
                            Planes.Extract(image.Row(y).Slice(left * n, wide * n), line.AsSpan(0, wide), channel, n);
                            SampleConversion.ToBytes(line.AsSpan(0, wide), packed[..wide]);
                            for (int x = 0; x < wide; x++) t[(left + x) * height + y] = packed[x];
                        }
                    }
                    ArrayPool<float>.Shared.Return(line);
                });
                output.Advance(plane);
            }
            output.GetSpan(8)[..padding].Clear();
            output.Advance(padding);
        }
    }
}
