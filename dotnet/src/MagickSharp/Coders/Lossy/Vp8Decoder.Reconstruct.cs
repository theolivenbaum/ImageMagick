using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

internal sealed partial class Vp8Decoder
{
    // The work area: a row above each block, and four columns left of it.
    private const int YAt = 40, UAt = YAt + 17 * Vp8Predict.Stride, VAt = UAt + 16, WorkSize = 26 * Vp8Predict.Stride + 32;

    /// <summary>Per macroblock the index into <see cref="_strengths"/> and 8 if inner edges are filtered.</summary>
    private byte[] _filters = [];

    public void Decode()
    {
        int blocks = _columns * _rows;
        _y = ArrayPool<byte>.Shared.Rent(blocks * 256);
        _u = ArrayPool<byte>.Shared.Rent(blocks * 64);
        _v = ArrayPool<byte>.Shared.Rent(blocks * 64);
        _topModes = new byte[_columns * 4];
        _topNonZero = new byte[_columns * 2];
        _topY = new byte[_columns * 16];
        _topU = new byte[_columns * 8];
        _topV = new byte[_columns * 8];
        _filters = new byte[blocks];
        bool parallel = RowParallel.ThreadCount(_rows, _columns * 1024L) > 1;
        Row[] ring = new Row[parallel ? Math.Min(16, _rows) : 1];
        for (int i = 0; i < ring.Length; i++) ring[i] = new Row(_columns);
        byte[] work = new byte[WorkSize];
        try
        {
            Action<int> parse = y => ParseRow(y, ring[y % ring.Length]), reconstruct = y => ReconstructRow(y, ring[y % ring.Length], work);
            if (_filterType == 0) StagedRows.Run(_rows, ring.Length, parallel, parse, reconstruct);
            else StagedRows.Run(_rows, ring.Length, parallel, parse, reconstruct, FilterRow);
        }
        finally
        {
            foreach (Row r in ring) r.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (byte[] plane in (ReadOnlySpan<byte[]>)[_y, _u, _v])
            if (plane.Length > 0) ArrayPool<byte>.Shared.Return(plane);
        _y = _u = _v = [];
    }

    private void ReconstructRow(int mbY, Row row, Span<byte> work)
    {
        const int S = Vp8Predict.Stride;
        for (int j = 0; j < 16; j++) work[YAt + j * S - 1] = 129;
        for (int j = 0; j < 8; j++) work[UAt + j * S - 1] = work[VAt + j * S - 1] = 129;
        if (mbY > 0) work[YAt - 1 - S] = work[UAt - 1 - S] = work[VAt - 1 - S] = 129;
        else
        {
            work.Slice(YAt - S - 1, 21).Fill(127);
            work.Slice(UAt - S - 1, 9).Fill(127);
            work.Slice(VAt - S - 1, 9).Fill(127);
        }
        int yStride = _columns * 16, uvStride = _columns * 8;
        bool hasTop = mbY > 0;
        for (int x = 0; x < row.Blocks.Length; x++)
        {
            ref readonly Block b = ref row.Blocks[x];
            if (x > 0)
            {
                // The right columns of the previous macroblock become the left neighbours.
                for (int j = -1; j < 16; j++) work.Slice(YAt + j * S + 12, 4).CopyTo(work.Slice(YAt + j * S - 4, 4));
                for (int j = -1; j < 8; j++)
                {
                    work[UAt + j * S - 1] = work[UAt + j * S + 7];
                    work[VAt + j * S - 1] = work[VAt + j * S + 7];
                }
            }
            Span<byte> topY = _topY.AsSpan(x * 16), topU = _topU.AsSpan(x * 8, 8), topV = _topV.AsSpan(x * 8, 8);
            if (hasTop)
            {
                topY[..16].CopyTo(work[(YAt - S)..]);
                topU.CopyTo(work[(UAt - S)..]);
                topV.CopyTo(work[(VAt - S)..]);
            }
            ReadOnlySpan<short> c = row.Coefficients.AsSpan(x * CoefficientsPerBlock, CoefficientsPerBlock);
            uint bits = b.NonZeroY;
            if (b.Split)
            {
                Span<byte> right = work.Slice(YAt - S + 16, 4);
                if (hasTop)
                {
                    if (x == _columns - 1) right.Fill(topY[15]);
                    else topY.Slice(16, 4).CopyTo(right);
                }
                for (int j = 1; j < 4; j++) right.CopyTo(work[(YAt - S + 16 + 4 * j * S)..]);
                ulong modes = b.Modes;
                for (int n = 0; n < 16; n++, bits <<= 2, modes >>= 4)
                {
                    int at = YAt + (n >> 2) * 4 * S + (n & 3) * 4;
                    Vp8Predict.Luma4((int)modes & 15, work, at);
                    Add(bits >> 30, c.Slice(n * 16, 16), work, at);
                }
            }
            else
            {
                Vp8Predict.Luma16((int)b.Modes, work, YAt, hasTop, x > 0);
                for (int n = 0; bits != 0; n += 2, bits <<= 4)
                {
                    int at = YAt + (n >> 2) * 4 * S + (n & 3) * 4;
                    if ((bits & 0xA0000000) != 0) Vp8Predict.AddTransform2(c.Slice(n * 16, 32), work, at);
                    else
                    {
                        if ((bits & 0x40000000) != 0) Vp8Predict.AddDc(c[n * 16], work, at);
                        if ((bits & 0x10000000) != 0) Vp8Predict.AddDc(c[n * 16 + 16], work, at + 4);
                    }
                }
            }
            Vp8Predict.Chroma8(b.UvMode, work, UAt, hasTop, x > 0);
            Vp8Predict.Chroma8(b.UvMode, work, VAt, hasTop, x > 0);
            AddChroma(b.NonZeroUv, c.Slice(256, 64), work, UAt);
            AddChroma(b.NonZeroUv >> 8, c.Slice(320, 64), work, VAt);

            work.Slice(YAt + 15 * S, 16).CopyTo(topY);
            work.Slice(UAt + 7 * S, 8).CopyTo(topU);
            work.Slice(VAt + 7 * S, 8).CopyTo(topV);
            Span<byte> y = _y.AsSpan((mbY * yStride + x) * 16), u = _u.AsSpan((mbY * uvStride + x) * 8), v = _v.AsSpan((mbY * uvStride + x) * 8);
            for (int j = 0; j < 16; j++) Vector128.Create<byte>(work.Slice(YAt + j * S, 16)).CopyTo(y.Slice(j * yStride, 16));
            for (int j = 0; j < 8; j++)
            {
                Copy8(work.Slice(UAt + j * S, 8), u.Slice(j * uvStride, 8));
                Copy8(work.Slice(VAt + j * S, 8), v.Slice(j * uvStride, 8));
            }
            _filters[mbY * _columns + x] = (byte)(b.Segment * 2 + (b.Split ? 1 : 0) + (b.FilterInner ? 8 : 0));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy8(ReadOnlySpan<byte> from, Span<byte> to)
        => BinaryPrimitives.WriteUInt64LittleEndian(to, BinaryPrimitives.ReadUInt64LittleEndian(from));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(uint kind, ReadOnlySpan<short> c, Span<byte> work, int at)
    {
        if (kind > 1) Vp8Predict.AddTransform(c, work, at);
        else if (kind == 1) Vp8Predict.AddDc(c[0], work, at);
    }

    private static void AddChroma(uint bits, ReadOnlySpan<short> c, Span<byte> work, int at)
    {
        if ((bits & 0xFF) == 0) return;
        const int Below = 4 * Vp8Predict.Stride;
        if ((bits & 0xAA) != 0)
        {
            Vp8Predict.AddTransform2(c[..32], work, at);
            Vp8Predict.AddTransform2(c.Slice(32, 32), work, at + Below);
            return;
        }
        if (c[0] != 0) Vp8Predict.AddDc(c[0], work, at);
        if (c[16] != 0) Vp8Predict.AddDc(c[16], work, at + 4);
        if (c[32] != 0) Vp8Predict.AddDc(c[32], work, at + Below);
        if (c[48] != 0) Vp8Predict.AddDc(c[48], work, at + Below + 4);
    }

    private void FilterRow(int mbY)
    {
        int yStride = _columns * 16, uvStride = _columns * 8;
        for (int x = 0; x < _columns; x++)
        {
            int f = _filters[mbY * _columns + x];
            Vp8LoopFilter.Strength s = _strengths[f & 7];
            int yAt = (mbY * yStride + x) * 16;
            if (_filterType == 1) Vp8LoopFilter.Simple(_y, yAt, yStride, s, f > 7, x > 0, mbY > 0);
            else Vp8LoopFilter.Normal(_y, _u, _v, yAt, (mbY * uvStride + x) * 8, yStride, uvStride, s, f > 7, x > 0, mbY > 0);
        }
    }

    // ---- Output ----

    /// <summary>Scratch bytes that <see cref="ReadRow"/> needs.</summary>
    public int ScratchSize => 2 * (Width + 40);

    /// <summary>Writes row <paramref name="y"/> as RGB or RGBA bytes; can run on several threads.</summary>
    /// <param name="alpha">The alpha row for RGBA; empty for RGB.</param>
    public void ReadRow(int y, Span<byte> scratch, ReadOnlySpan<byte> alpha, Span<byte> target)
    {
        int stride = _columns * 8, half = Width + 1 >> 1, near = y >> 1, far = (y & 1) != 0 ? near + 1 : near - 1;
        if (far < 0 || far >= Height + 1 >> 1) far = near;
        Span<byte> u = scratch[..(Width + 40)], v = scratch.Slice(Width + 40, Width + 40);
        Upsample(_u.AsSpan(near * stride, half), _u.AsSpan(far * stride, half), u, Width);
        Upsample(_v.AsSpan(near * stride, half), _v.AsSpan(far * stride, half), v, Width);
        Vp8Color.ToRgb(_y.AsSpan(y * _columns * 16, Width), u, v, alpha, target);
    }

    /// <summary>Triangle filter: 9 parts of the nearest sample, 3 of each neighbour, 1 of the diagonal one.</summary>
    private static void Upsample(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, Span<byte> target, int width)
    {
        target[0] = (byte)(3 * near[0] + far[0] + 2 >> 2);
        int x = 1;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ushort> round = Vector256.Create((ushort)8);
            for (; x <= near.Length - 16; x += 16)
            {
                Vector256<ushort> s = Mix(near, far, x - 1), t = Mix(near, far, x);
                Vector256<ushort> first = s + s + s + t + round >>> 4, second = t + t + t + s + round >>> 4;
                (first | second << 8).AsByte().CopyTo(target.Slice(2 * x - 1, 32));
            }
        }
        for (; x < near.Length; x++)
        {
            int s = 3 * near[x - 1] + far[x - 1], t = 3 * near[x] + far[x];
            target[2 * x - 1] = (byte)(3 * s + t + 8 >> 4);
            target[2 * x] = (byte)(3 * t + s + 8 >> 4);
        }
        if ((width & 1) == 0) target[width - 1] = (byte)(3 * near[^1] + far[^1] + 2 >> 2);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Mix(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, int x)
        {
            Vector256<ushort> n = Vector256.WidenLower(Vector128.Create(near.Slice(x, 16)).ToVector256());
            return n + n + n + Vector256.WidenLower(Vector128.Create(far.Slice(x, 16)).ToVector256());
        }
    }
}
