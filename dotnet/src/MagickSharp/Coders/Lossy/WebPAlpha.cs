using System.Buffers;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>The alpha plane of lossy images (ALPH chunk); port of dec/alpha_dec.c and dsp/filters.c.</summary>
internal static class WebPAlpha
{
    /// <summary>Decodes the plane into a pooled array, one byte per pixel.</summary>
    internal static byte[] Decode(ReadOnlyMemory<byte> chunk, int width, int height)
    {
        if (chunk.Length <= 1) throw new MagickException("corrupt image: alpha data");
        int header = chunk.Span[0], method = header & 3, filter = header >> 2 & 3;
        if (method > 1 || (header >> 4 & 3) > 1 || header >> 6 != 0) throw new MagickException("corrupt image: alpha header");
        ReadOnlyMemory<byte> data = chunk[1..];
        long size = (long)width * height;
        if (method == 0 && data.Length < size) throw CoderSupport.Truncated();
        byte[] plane = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            if (method == 0)
            {
                data.Span[..(int)size].CopyTo(plane);
                Unfilter(filter, plane, width, 0, height);
                return plane;
            }
            using Vp8LDecoder decoder = new(data, width, height);
            decoder.ReadHeader();
            decoder.Decode((y, rows, argb) =>
            {
                ExtractGreen(argb, plane.AsSpan(y * width, rows * width));
                Unfilter(filter, plane, width, y, rows);
            });
            return plane;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(plane);
            throw;
        }
    }

    private static void ExtractGreen(ReadOnlySpan<uint> argb, Span<byte> target)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
            for (; i <= target.Length - 32; i += 32)
            {
                Vector256<uint> mask = Vector256.Create(255u);
                Vector256<ushort> a = Vector256.Narrow(Vector256.Create(argb.Slice(i, 8)) >>> 8 & mask, Vector256.Create(argb.Slice(i + 8, 8)) >>> 8 & mask);
                Vector256<ushort> b = Vector256.Narrow(Vector256.Create(argb.Slice(i + 16, 8)) >>> 8 & mask, Vector256.Create(argb.Slice(i + 24, 8)) >>> 8 & mask);
                Vector256.Narrow(a, b).CopyTo(target.Slice(i, 32));
            }
        for (; i < target.Length; i++) target[i] = (byte)(argb[i] >> 8);
    }

    private static void Unfilter(int filter, Span<byte> plane, int width, int firstRow, int rows)
    {
        if (filter == 0) return;
        for (int y = firstRow; y < firstRow + rows; y++)
        {
            Span<byte> row = plane.Slice(y * width, width);
            if (y == 0 || filter == 1)
            {
                int left = y == 0 ? 0 : plane[(y - 1) * width];
                foreach (ref byte b in row) b = (byte)(left += b);
                continue;
            }
            ReadOnlySpan<byte> above = plane.Slice((y - 1) * width, width);
            if (filter == 2) System.Numerics.Tensors.TensorPrimitives.Add(row, above, row);
            else
            {
                int left = above[0], corner = left;
                for (int x = 0; x < row.Length; x++)
                {
                    int top = above[x];
                    row[x] = (byte)(left = (byte)(row[x] + Math.Clamp(left + top - corner, 0, 255)));
                    corner = top;
                }
            }
        }
    }
}
