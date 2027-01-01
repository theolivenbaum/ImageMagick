using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Formats;

/// <summary>
/// Bi-level compression after ITU-T Recommendation T.82 (JBIG1), written from its text; section numbers refer to it.
/// Encoder and decoder share the modelling, <see cref="JbigModel"/>, and differ in the arithmetic coder.
/// </summary>
internal static class JbigCodec
{
    // Marker codes that follow an escape byte (6.2, table 2).
    internal const byte Escape = 0xff, Stuff = 0, StripeEnd = 2, StripeReset = 3, Abort = 4, NewLength = 5, MoveTemplate = 6, Comment = 7;
    // Order and options bytes (tables 7 and 8).
    internal const int LayersFirst = 8, Sequential = 4, Interleave = 2, StripeMiddle = 1;
    internal const int TwoLines = 0x40, VariableLength = 0x20, TypicalDifferential = 0x10, TypicalBase = 8, Deterministic = 4, PrivateTable = 2, LastTable = 1;

    internal static long Halve(long size, int times)
    {
        for (; times > 0 && size > 1; times--) size = (size + 1) / 2;
        return size;
    }

    // ---- decoding

    /// <summary>Decodes the first plane of a bi-level image entity, one byte (0 or 1) per pixel.</summary>
    internal static JbigBitmap Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20) throw Ended();
        int first = data[0], last = data[1], planes = data[2], order = data[18], options = data[19];
        long width = BinaryPrimitives.ReadUInt32BigEndian(data[4..]), height = BinaryPrimitives.ReadUInt32BigEndian(data[8..]), stripe = BinaryPrimitives.ReadUInt32BigEndian(data[12..]);
        int wrong = first > last ? 1 : data[3] != 0 ? 2 : (order & 0xf0) != 0 ? 3 : (options & 0x80) != 0 ? 4 : 0;
        if (wrong != 0) throw Invalid(wrong, "improper image header");
        // An entity that starts at a higher layer adds to an earlier one, which is not there; nor does the original read high to low.
        if (first != 0) throw new JbigException(129, "corrupt image: unsupported JBIG order");
        wrong = planes == 0 ? 5 : width == 0 ? 6 : height == 0 ? 7 : stripe == 0 ? 8 : data[16] > 127 ? 9 : 0;
        if (wrong != 0) throw Invalid(wrong, "improper image header");
        if (last > 30 || (order & LayersFirst) != 0 && last > 0) throw new JbigException(last > 31 ? 114 : last == 31 ? 115 : 117, "corrupt image: unsupported JBIG order");
        // Table 11: which of stripe (0), layer (1) and plane (2) the outer, middle and inner loop run over.
        ReadOnlySpan<int> loops = (order & 7) switch
        {
            0 => [2, 1, 0],
            Interleave => [1, 2, 0],
            Interleave | StripeMiddle => [1, 0, 2],
            Sequential => [0, 2, 1],
            Sequential | StripeMiddle => [2, 0, 1],
            Sequential | Interleave => [0, 1, 2],
            _ => throw Invalid(10, "unsupported JBIG order"),
        };
        // The true length may only come after the stripes; the one announced is then a guess that is large enough.
        if ((options & VariableLength) != 0) height = Length(data, height, options);
        // A stripe of blank lines takes two bytes, so that a blank page can be tiny. No more than that is believed.
        long stripes = (Halve(height, last) + stripe - 1) / stripe;
        if (stripes * (last + 1) * planes * 2 > data.Length || width > 1 << 28 || height > 1 << 28
            || (double)width * height > Math.Max(1 << 24, 65536.0 * data.Length)) throw Ended();
        int at = 20;
        byte[]? prediction = null;
        if ((options & Deterministic) != 0)
        {
            ReadOnlySpan<byte> table = JbigTables.Prediction;
            if ((options & (PrivateTable | LastTable)) == PrivateTable)
            {
                if (data.Length < at + 1728) throw Ended();
                table = data.Slice(at, 1728);
                at += 1728;
            }
            prediction = JbigModel.Expand(table);
        }

        JbigBitmap[] layers = new JbigBitmap[last + 1];
        JbigModel[] models = new JbigModel[last + 1];
        byte[] scratch = Zlib.Pool.Rent(data.Length + 8);
        try
        {
            for (int d = 0; d <= last; d++)
            {
                layers[d] = new((int)Halve(width, last - d), (int)Halve(height, last - d));
                models[d] = new(layers[d], d == 0 ? null : layers[d - 1], options, prediction);
            }
            Span<int> i = stackalloc int[3];
            i.Clear();
            Span<(int Line, int X, int Y)> moves = stackalloc (int, int, int)[4];
            while (true)
            {
                (int s, int d, int p) = (i[loops.IndexOf(0)], i[loops.IndexOf(1)], i[loops.IndexOf(2)]);
                int from = (int)Math.Min((s * stripe) << d, int.MaxValue), to = (int)Math.Min((s + 1) * stripe << d, layers[d].Height);
                int moved = Floating(data, ref at, moves);
                int length = Unstuff(data[at..], scratch, out int used);
                at += used;
                if (p == 0 && from < to)
                {
                    JbigDecoder coder = new(scratch.AsSpan(0, length + 8));
                    models[d].Stripe(ref coder, from, to, moves[..moved], default);
                }
                if (data[at - 1] == StripeReset && p == 0) models[d].Reset(to);

                int loop = 2;
                for (; loop >= 0; loop--)
                {
                    if (++i[loop] < (loops[loop] switch { 0 => stripes, 1 => last + 1, _ => planes })) break;
                    i[loop] = 0;
                }
                if (loop < 0) break;
            }
            JbigBitmap result = layers[last];
            layers[last] = null!;
            return result;
        }
        finally
        {
            Zlib.Pool.Return(scratch);
            foreach (JbigBitmap? b in layers) b?.Dispose();
        }
    }

    /// <summary>Looks for the marker segment with a new length (6.2.6.2).</summary>
    private static long Length(ReadOnlySpan<byte> data, long announced, int options)
    {
        long at = (options & (Deterministic | PrivateTable | LastTable)) == (Deterministic | PrivateTable) ? 20 + 1728 : 20;
        while (at < data.Length && data[(int)at..].IndexOf(Escape) is >= 0 and var n && at + n + 6 <= data.Length)
        {
            at += n + 6;
            uint value = BinaryPrimitives.ReadUInt32BigEndian(data[((int)at - 4)..]);
            switch (data[(int)at - 5])
            {
                case NewLength: return value > 0 && value <= announced ? value : throw Invalid(value == 0 ? 7 : 12, "bad JBIG length");
                case Comment: at += value; break;
                case MoveTemplate: at += 2; break;
                default: at -= 4; break;
            }
        }
        return announced;
    }

    /// <summary>The marker segments between stripes (6.2.6).</summary>
    private static int Floating(ReadOnlySpan<byte> data, ref int at, Span<(int, int, int)> moves)
    {
        int moved = 0;
        while (at + 1 < data.Length && data[at] == Escape)
        {
            int kind = data[at + 1];
            if (kind is not (Abort or NewLength or MoveTemplate or Comment)) break;
            if (kind == Abort) throw new JbigException(64, "corrupt image: aborted JBIG data");
            if (data.Length < at + (kind == MoveTemplate ? 8 : 6)) throw Ended();
            uint value = BinaryPrimitives.ReadUInt32BigEndian(data[(at + 2)..]);
            at += 6;
            if (kind == Comment) at = (int)Math.Min((long)at + value, data.Length);
            else if (kind == NewLength) continue;
            else
            {
                if (moved == moves.Length || value > int.MaxValue) throw Invalid(11, "bad JBIG template");
                (int x, int y) = ((sbyte)data[at], data[at + 1]);
                if (y == 0 && x < 0) throw Invalid(11, "bad JBIG template");
                moves[moved++] = ((int)value, x, y);
                at += 2;
            }
        }
        return moved;
    }

    /// <summary>Takes the data of a stripe up to and including its end marker. Eight zero bytes follow the result.</summary>
    private static int Unstuff(ReadOnlySpan<byte> s, Span<byte> target, out int used)
    {
        int length = 0;
        used = 0;
        while (true)
        {
            int n = s[used..].IndexOf(Escape);
            if (n < 0 || used + n + 1 >= s.Length) throw Ended();
            s.Slice(used, n).CopyTo(target[length..]);
            length += n;
            used += n + 2;
            switch (s[used - 1])
            {
                case Stuff:
                    target[length++] = Escape;
                    break;
                case StripeEnd or StripeReset:
                    target.Slice(length, 8).Clear();
                    return length;
                case Abort: throw new JbigException(64, "corrupt image: aborted JBIG data");
                default: throw new JbigException(80, "corrupt image: unexpected JBIG marker");
            }
        }
    }

    private static JbigException Ended() => new(32, CoderSupport.Truncated().Message);

    private static JbigException Invalid(int detail, string what) => new(96 + detail, CoderSupport.Corrupt(what).Message);

    // ---- encoding

    /// <summary>Encodes one plane: layers one after the other, the smallest first.</summary>
    /// <param name="image">One byte (0 or 1) per pixel. Not disposed.</param>
    internal static void Encode(JbigBitmap image, int layers, IBufferWriter<byte> output)
    {
        const int Order = Interleave | StripeMiddle, Options = TypicalDifferential | TypicalBase | Deterministic, Reach = 8;
        // About 35 stripes, as T.82 suggests, but of no more than 128 lines in the full image.
        long stripe = Halve(image.Height, layers) / 35;
        while (stripe << layers > 128) stripe--;
        stripe = Math.Max(stripe, 2);
        Span<byte> header = output.GetSpan(20)[..20];
        header.Clear();
        (header[1], header[2], header[16], header[18], header[19]) = ((byte)layers, 1, Reach, Order, Options);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], (uint)image.Height);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..], (uint)stripe);
        output.Advance(20);

        byte[] prediction = JbigModel.Expand(JbigTables.Prediction);
        JbigBitmap[] bitmaps = new JbigBitmap[layers + 1];
        PooledBufferWriter[] parts = new PooledBufferWriter[layers + 1];
        try
        {
            bitmaps[layers] = image;
            for (int d = layers; d > 0; d--) bitmaps[d - 1] = bitmaps[d].Reduce();
            // The layers do not depend on each other's coded data.
            RowParallel.ForRange(layers + 1, (long)image.Width * image.Height * 8 / (layers + 1), (from, to) =>
            {
                for (int d = from; d < to; d++) parts[d] = EncodeLayer(bitmaps[d], d == 0 ? null : bitmaps[d - 1], Options, prediction, (int)stripe << d, Reach);
            });
            foreach (PooledBufferWriter part in parts) output.Write(part.WrittenSpan);
        }
        finally
        {
            foreach (PooledBufferWriter? part in parts) part?.Dispose();
            for (int d = 0; d < layers; d++) bitmaps[d]?.Dispose();
        }
    }

    private static PooledBufferWriter EncodeLayer(JbigBitmap image, JbigBitmap? low, int options, byte[] prediction, int stripe, int reach)
    {
        PooledBufferWriter w = new();
        using PooledBufferWriter coded = new();
        JbigModel model = new(image, low, options, prediction);
        for (int from = 0; from < image.Height; from += stripe)
        {
            coded.Clear();
            JbigEncoder coder = new(coded);
            JbigStatistics statistics = new(reach);
            model.Stripe(ref coder, from, Math.Min(from + stripe, image.Height), default, statistics);
            coder.Flush();
            if (statistics.MovedAt >= 0)
            {
                Span<byte> t = w.GetSpan(8);
                (t[0], t[1], t[6], t[7]) = (Escape, MoveTemplate, (byte)statistics.MovedTo, 0);
                BinaryPrimitives.WriteInt32BigEndian(t[2..], statistics.MovedAt);
                w.Advance(8);
            }
            ReadOnlySpan<byte> s = coded.WrittenSpan.TrimEnd((byte)0);
            for (int n; (n = s.IndexOf(Escape)) >= 0; s = s[(n + 1)..])
            {
                w.Write(s[..(n + 1)]);
                w.WriteByte(Stuff);
            }
            w.Write(s);
            w.WriteByte(Escape);
            w.WriteByte(StripeEnd);
        }
        return w;
    }
}

/// <summary>A bitmap with one byte per pixel, a border of background pixels at the sides and a line of them above.</summary>
internal sealed class JbigBitmap : IDisposable
{
    /// <summary>As far as an adaptive pixel can reach.</summary>
    internal const int Border = 128;
    internal readonly int Width, Height, Stride;
    internal readonly byte[] Data;

    internal JbigBitmap(int width, int height)
    {
        (Width, Height, Stride) = (width, height, width + 2 * Border);
        int size = CoderSupport.Size((height + 1L) * Stride);
        Data = Zlib.Pool.Rent(size);
        Data.AsSpan(0, size).Clear();
    }

    /// <summary>Position of the first pixel of a line. Line -1 is background.</summary>
    internal int Line(int y) => (y + 1) * Stride + Border;
    internal Span<byte> Row(int y) => Data.AsSpan(Line(y), Width);
    public void Dispose() => Zlib.Pool.Return(Data);

    /// <summary>The next lower resolution (6.3).</summary>
    internal JbigBitmap Reduce()
    {
        JbigBitmap low = new((Width + 1) / 2, (Height + 1) / 2);
        byte[] table = new byte[4096];
        ReadOnlySpan<byte> bits = JbigTables.Reduction;
        for (int i = 0; i < table.Length; i++) table[i] = (byte)(bits[i >> 3] >> (7 - (i & 7)) & 1);
        for (int y = 0; y < low.Height; y++)
        {
            int count = 2 * low.Width + 1;
            // Element 0 is the pixel left of the first; the line after the last repeats that.
            ReadOnlySpan<byte> above = Data.AsSpan(Line(2 * y - 1) - 1, count), upper = Data.AsSpan(Line(2 * y) - 1, count),
                lower = Data.AsSpan(Line(Math.Min(2 * y + 1, Height - 1)) - 1, count), lowAbove = low.Data.AsSpan(low.Line(y - 1), low.Width);
            Span<byte> t = low.Row(y);
            int left = 0, corner = 0;
            for (int x = 0; x < t.Length && x < lowAbove.Length; x++)
            {
                ReadOnlySpan<byte> a = above.Slice(2 * x, 3), b = upper.Slice(2 * x, 3), c = lower.Slice(2 * x, 3);
                int up = lowAbove[x];
                int index = corner << 11 | up << 10 | left << 9 | a[0] << 8 | a[1] << 7 | a[2] << 6 | b[0] << 5 | b[1] << 4 | b[2] << 3 | c[0] << 2 | c[1] << 1 | c[2];
                left = table[index & 0xfff];
                t[x] = (byte)left;
                corner = up;
            }
        }
        return low;
    }
}

/// <summary>Annex C: whether another position of the adaptive pixel would predict better. Used up after one stripe.</summary>
internal sealed class JbigStatistics(int reach)
{
    internal readonly int Reach = reach;
    /// <summary>Coincidences with the default position, then with 1 to 8 pixels to the left.</summary>
    internal int Default, All;
    internal readonly int[] Left = new int[reach + 1];
    /// <summary>The line of the stripe from which the new position holds, or -1.</summary>
    internal int MovedAt = -1, MovedTo;

    /// <summary>Figure C.2.</summary>
    /// <param name="nearest">The first position that is not part of the template anyway.</param>
    internal bool Check(int current, int nearest, out int best)
    {
        ReadOnlySpan<int> left = Left.AsSpan(nearest);
        int leftMost = int.MinValue, leftLeast = int.MaxValue;
        foreach (int c in left) (leftMost, leftLeast) = (Math.Max(leftMost, c), Math.Min(leftLeast, c));
        int most = Math.Max(Default, leftMost), least = Math.Min(Default, leftLeast), old = current == 0 ? Default : Left[current];
        best = Default == most ? 0 : nearest + left.IndexOf(most);
        return All - most < All >> 3 && most - old > All - most && most - old > All >> 4 && most - (All - old) > All - most
            && most - (All - old) > All >> 4 && most - least > All >> 2 && (current != 0 || leftMost - leftLeast > All >> 3);
    }
}

/// <summary>An arithmetic decoder or encoder.</summary>
internal interface IJbigCoder
{
    static abstract bool Encoding { get; }
    /// <summary>Encodes a pixel, or decodes one and ignores the argument.</summary>
    /// <param name="state">Probability state; the likelier colour in the highest bit.</param>
    int Code(ref byte state, int pixel);
}

/// <summary>The modelling of one layer of one plane: typical and deterministic prediction and the contexts.</summary>
internal sealed class JbigModel(JbigBitmap high, JbigBitmap? low, int options, byte[]? prediction)
{
    /// <summary>The contexts of figures 11, 12 and 8, which also code the flags of typical prediction.</summary>
    private const int ThreeLineFlag = 0x0e5, TwoLineFlag = 0x195, DifferentialFlag = 0xc3f;
    /// <summary>Where the tables of the phases start.</summary>
    private const int Phase1 = 256, Phase2 = 768, Phase3 = 2816;
    private readonly byte[] _states = new byte[low is null ? 1024 : 4096];
    private bool _typical;
    private int _x, _y, _top;

    internal static byte[] Expand(ReadOnlySpan<byte> packed)
    {
        byte[] table = new byte[4 * packed.Length];
        for (int i = 0; i < table.Length; i++)
        {
            // The high bit alone says that there is no prediction.
            int v = packed[i >> 2] >> (6 - 2 * (i & 3)) & 3;
            table[i] = (byte)Math.Min(v, 2);
        }
        return table;
    }

    /// <summary>What a stripe that ends with a reset means for the next (6.2.5): it starts like an image.</summary>
    internal void Reset(int nextLine)
    {
        _states.AsSpan().Clear();
        (_typical, _x, _y, _top) = (false, 0, 0, nextLine);
    }

    internal void Stripe<T>(ref T coder, int from, int to, scoped ReadOnlySpan<(int Line, int X, int Y)> moves, JbigStatistics? statistics) where T : struct, IJbigCoder, allows ref struct
    {
        byte[] typical = low is null ? [] : Zlib.Pool.Rent(low.Width);
        try
        {
            for (int y = from; y < to; y++)
            {
                while (moves.Length > 0 && moves[0].Line <= y - from)
                {
                    (_, _x, _y) = moves[0];
                    moves = moves[1..];
                }
                bool count = statistics is { MovedAt: -1 } && statistics.All <= 2048;
                if (low is null) BaseLine(ref coder, y, count ? statistics : null);
                else DifferentialLine(ref coder, y, to, typical, count ? statistics : null);
                if (!count || statistics!.All <= 2048) continue;
                if (!statistics.Check(_x, low is not null || (options & JbigCodec.TwoLines) == 0 ? 3 : 5, out int best) || y + 1 == to && to == high.Height) continue;
                (_x, _y) = (best, 0);
                (statistics.MovedAt, statistics.MovedTo) = (y + 1 - from, best);
            }
        }
        finally { if (low is not null) Zlib.Pool.Return(typical); }
    }

    private int Above(JbigBitmap b, int y, int top) => b.Line(y < top ? -1 : y);

    private void BaseLine<T>(ref T coder, int y, JbigStatistics? statistics) where T : struct, IJbigCoder, allows ref struct
    {
        int width = high.Width, line = high.Line(y), above = Above(high, y - 1, _top);
        byte[] data = high.Data;
        bool two = (options & JbigCodec.TwoLines) != 0;
        if ((options & JbigCodec.TypicalBase) != 0)
        {
            bool same = T.Encoding && data.AsSpan(line, width).SequenceEqual(data.AsSpan(above, width));
            // The flag tells whether the line is as typical as the one before.
            same = coder.Code(ref _states[two ? TwoLineFlag : ThreeLineFlag], same == _typical ? 1 : 0) != 0 == _typical;
            _typical = same;
            if (same)
            {
                if (!T.Encoding) data.AsSpan(above, width).CopyTo(data.AsSpan(line, width));
                return;
            }
        }
        // Element x + 2 of each is the pixel at x.
        Span<byte> r = data.AsSpan(line - 2, width + 5);
        ReadOnlySpan<byte> a = data.AsSpan(above - 2, r.Length), b = data.AsSpan(Above(high, y - 2, _top) - 2, r.Length);
        bool moved = (_x | _y) != 0;
        ReadOnlySpan<byte> free = data.AsSpan(moved ? Above(high, y - _y, _top) - _x : above, width);
        Span<byte> states = _states.AsSpan(0, 1024);
        if (two)
        {
            int up = a[2] << 1 | a[3], left = 0;
            for (int x = 0; x < free.Length && x + 4 < a.Length && x + 4 < r.Length; x++)
            {
                up = up << 1 & 0x3f | a[x + 4];
                int context = up << 4 | left;
                if (moved) context = context & ~0x10 | free[x] << 4;
                int v = coder.Code(ref states[context & 0x3ff], r[x + 2]);
                r[x + 2] = (byte)v;
                left = left << 1 & 15 | v;
                if (statistics is not null && x >= statistics.Reach && x < width - 2) Count(statistics, r.Slice(x + 2 - 8, 8), v, a[x + 4]);
            }
            return;
        }
        int top = b[2], middle = a[2] << 1 | a[3], before = 0;
        for (int x = 0; x < free.Length && x + 4 < a.Length && x + 4 < b.Length && x + 4 < r.Length; x++)
        {
            top = top << 1 & 7 | b[x + 3];
            middle = middle << 1 & 31 | a[x + 4];
            int context = top << 7 | middle << 2 | before;
            if (moved) context = context & ~4 | free[x] << 2;
            int v = coder.Code(ref states[context & 0x3ff], r[x + 2]);
            r[x + 2] = (byte)v;
            before = before << 1 & 3 | v;
            if (statistics is not null && x >= statistics.Reach && x < width - 2) Count(statistics, r.Slice(x + 2 - 8, 8), v, a[x + 4]);
        }
    }

    private static void Count(JbigStatistics s, ReadOnlySpan<byte> before, int pixel, int byDefault)
    {
        s.All++;
        if (pixel == byDefault) s.Default++;
        ulong differs = BinaryPrimitives.ReadUInt64BigEndian(before) ^ (ulong)pixel * 0x0101010101010101;
        for (int i = 1; i < s.Left.Length; i++, differs >>= 8) s.Left[i] += (int)(~differs & 1);
    }

    /// <summary>Colours of low resolution pixels that all their neighbours share, else 2 (figure 9).</summary>
    private static void Typical(JbigBitmap low, int above, int line, int below, Span<byte> target)
    {
        int width = target.Length, x = 0;
        ReadOnlySpan<byte> a = low.Data.AsSpan(above - 1, width + 2), b = low.Data.AsSpan(line - 1, width + 2), c = low.Data.AsSpan(below - 1, width + 2);
        int n = Vector<byte>.Count;
        for (; x + n + 2 <= a.Length && x + n <= width; x += n)
        {
            Vector<byte> any = default, all = Vector<byte>.One;
            for (int k = 0; k < 3; k++)
            {
                Vector<byte> u = new(a.Slice(x + k)), v = new(b.Slice(x + k)), w = new(c.Slice(x + k));
                any |= u | v | w;
                all &= u & v & w;
            }
            // 2 where some but not all are set.
            Vector.ConditionalSelect(Vector.Equals(any, all), any, new Vector<byte>(2)).CopyTo(target[x..]);
        }
        for (; x < width; x++)
        {
            int sum = a[x] + a[x + 1] + a[x + 2] + b[x] + b[x + 1] + b[x + 2] + c[x] + c[x + 1] + c[x + 2];
            target[x] = (byte)(sum == 0 ? 0 : sum == 9 ? 1 : 2);
        }
    }

    private void DifferentialLine<T>(ref T coder, int y, int end, byte[] rented, JbigStatistics? statistics) where T : struct, IJbigCoder, allows ref struct
    {
        JbigBitmap small = low!;
        int width = high.Width, lowTop = (_top + 1) / 2, lowY = y / 2, phase = (y & 1) << 11;
        byte[] data = high.Data;
        int lowAbove = Above(small, lowY - 1, lowTop), lowLine = small.Line(lowY), lowBelow = small.Line(Math.Min(lowY + 1, (end + 1) / 2 - 1));
        Span<byte> typical = rented.AsSpan(0, small.Width);
        if ((y & 1) == 0)
        {
            if ((options & JbigCodec.TypicalDifferential) == 0) typical.Fill(2);
            else
            {
                Typical(small, lowAbove, lowLine, lowBelow, typical);
                bool exception = T.Encoding && !Holds(typical, y);
                if (coder.Code(ref _states[DifferentialFlag], exception ? 1 : 0) != 0) typical.Fill(2);
            }
        }
        // Element x + 2 of each is the pixel at x; of the lower layer x + 1.
        int size = 2 * small.Width + 4, above = Above(high, y - 1, _top);
        Span<byte> r = data.AsSpan(high.Line(y) - 2, size);
        ReadOnlySpan<byte> a = data.AsSpan(above - 2, size), b = data.AsSpan(Above(high, y - 2, _top) - 2, size);
        ReadOnlySpan<byte> l0 = small.Data.AsSpan(lowAbove - 1, small.Width + 2), l1 = small.Data.AsSpan(lowLine - 1, l0.Length), l2 = small.Data.AsSpan(lowBelow - 1, l0.Length);
        bool moved = (_x | _y) != 0;
        ReadOnlySpan<byte> free = moved ? data.AsSpan(Above(high, y - _y, _top) - _x, size) : a[1..];
        Span<byte> states = _states.AsSpan(0, 4096);
        ReadOnlySpan<byte> table = prediction;
        for (int i = 0; i < typical.Length; i++)
        {
            int x = 2 * i, known = typical[i];
            bool both = x + 1 < width;
            if (known != 2)
            {
                r[x + 2] = (byte)known;
                if (both) r[x + 3] = (byte)known;
                continue;
            }
            ReadOnlySpan<byte> aa = a.Slice(x, 6 - 1), bb = b.Slice(x, 5), p0 = l0.Slice(i, 3), p1 = l1.Slice(i, 3), p2 = l2.Slice(i, 3);
            Span<byte> rr = r.Slice(x, 4);
            int low0 = p1[0] << 3 | p1[1] << 2 | p2[0] << 1 | p2[1], low1 = p1[1] << 3 | p1[2] << 2 | p2[1] << 1 | p2[2], corner = p0[0] | p0[1] << 1 | p1[0] << 2 | p1[1] << 3;

            // The even pixel, then the odd one.
            int v = 2;
            if (table.Length != 0)
            {
                int index = phase == 0
                    ? corner | aa[1] << 4 | aa[2] << 5 | aa[3] << 6 | rr[1] << 7
                    : Phase2 + (corner | bb[1] << 4 | bb[2] << 5 | bb[3] << 6 | aa[1] << 7 | aa[2] << 8 | aa[3] << 9 | rr[1] << 10);
                v = table[index];
            }
            if (v == 2)
            {
                int context = phase | low0 << 6 | bb[2] << 5 | free[x] << 4 | aa[2] << 3 | aa[3] << 2 | rr[0] << 1 | rr[1];
                v = coder.Code(ref states[context & 0xfff], rr[2]);
                if (statistics is not null && x >= statistics.Reach) Count(statistics, r.Slice(x + 2 - 8, 8), v, aa[1]);
            }
            rr[2] = (byte)v;
            if (!both) continue;
            v = 2;
            if (table.Length != 0)
            {
                int index = phase == 0
                    ? Phase1 + (corner | aa[1] << 4 | aa[2] << 5 | aa[3] << 6 | rr[1] << 7 | rr[2] << 8)
                    : Phase3 + (corner | bb[1] << 4 | bb[2] << 5 | bb[3] << 6 | aa[1] << 7 | aa[2] << 8 | aa[3] << 9 | rr[1] << 10 | rr[2] << 11);
                v = table[index];
            }
            if (v == 2)
            {
                int context = phase | 1 << 10 | low1 << 6 | bb[3] << 5 | free[x + 1] << 4 | aa[3] << 3 | aa[4] << 2 | rr[1] << 1 | rr[2];
                v = coder.Code(ref states[context & 0xfff], rr[3]);
                if (statistics is not null && x + 1 >= statistics.Reach) Count(statistics, r.Slice(x + 3 - 8, 8), v, aa[2]);
            }
            rr[3] = (byte)v;
        }
    }

    /// <summary>Whether all high resolution pixels of a pair of lines are as typical prediction has them.</summary>
    private bool Holds(ReadOnlySpan<byte> typical, int y)
    {
        ReadOnlySpan<byte> upper = high.Row(y), lower = high.Row(Math.Min(y + 1, high.Height - 1));
        for (int i = 0; i < typical.Length; i++)
        {
            int v = typical[i], x = 2 * i;
            if (v == 2) continue;
            if (upper[x] != v || lower[x] != v || x + 1 < upper.Length && (upper[x + 1] != v || lower[x + 1] != v)) return false;
        }
        return true;
    }
}

/// <summary>The arithmetic decoder of 6.8.3, with a wide code register.</summary>
internal ref struct JbigDecoder : IJbigCoder
{
    private ReadOnlySpan<byte> _data;
    private readonly ReadOnlySpan<uint> _states = JpegArithmetic.States;
    private ulong _code;
    private uint _interval = 0x10000;
    /// <summary>Bits of the register below the 16 that are compared.</summary>
    private int _spare;

    public static bool Encoding => false;

    /// <param name="data">Unstuffed; zero bytes follow, as they do for ever after its end.</param>
    internal JbigDecoder(ReadOnlySpan<byte> data)
    {
        _data = data;
        _spare = -16;
        Fill();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Fill()
    {
        for (; _spare <= 40; _spare += 8)
        {
            if (_data.Length == 0) continue;
            _code |= (ulong)_data[0] << (40 - _spare);
            _data = _data[1..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Code(ref byte state, int pixel)
    {
        int s = state;
        uint e = _states[(s & 0x7f) % 114], less = e >> 16, more = _interval - less;
        ulong bound = (ulong)more << 48;
        int v = s >> 7;
        if (_code < bound)
        {
            if (more >= 0x8000)
            {
                _interval = more;
                return v;
            }
            // Where the likelier part is the smaller one, the two are exchanged.
            if (more < less) v = Unlikely(ref state, s, e);
            else state = (byte)(s & 0x80 | (int)(e >> 8 & 0x7f));
        }
        else
        {
            _code -= bound;
            if (more < less) state = (byte)(s & 0x80 | (int)(e >> 8 & 0x7f));
            else v = Unlikely(ref state, s, e);
            more = less;
        }
        int shift = BitOperations.LeadingZeroCount(more) - 16;
        _interval = more << shift;
        _code <<= shift;
        if ((_spare -= shift) < 0) Fill();
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Unlikely(ref byte state, int s, uint e)
    {
        state = (byte)(s & 0x80 ^ (int)(e & 0xff));
        return s >> 7 ^ 1;
    }
}

/// <summary>The arithmetic encoder of 6.8.2. Its output is not stuffed.</summary>
internal ref struct JbigEncoder(PooledBufferWriter output) : IJbigCoder
{
    private readonly PooledBufferWriter _output = output;
    private readonly ReadOnlySpan<uint> _states = JpegArithmetic.States;
    private uint _code, _interval = 0x10000;
    private int _count = 11, _stacked, _buffer = -1;

    public static bool Encoding => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Code(ref byte state, int pixel)
    {
        int s = state;
        uint e = _states[(s & 0x7f) % 114], less = e >> 16, more = _interval - less;
        if (pixel == s >> 7)
        {
            if (more >= 0x8000)
            {
                _interval = more;
                return pixel;
            }
            if (more < less)
            {
                _code += more;
                more = less;
            }
            state = (byte)(s & 0x80 | (int)(e >> 8 & 0x7f));
        }
        else
        {
            if (more >= less)
            {
                _code += more;
                more = less;
            }
            state = (byte)(s & 0x80 ^ (int)(e & 0xff));
        }
        int shift = BitOperations.LeadingZeroCount(more) - 16;
        _interval = more << shift;
        while (shift >= _count)
        {
            shift -= _count;
            _code <<= _count;
            Emit();
            _count = 8;
        }
        _code <<= shift;
        _count -= shift;
        return pixel;
    }

    private void Emit()
    {
        int b = (int)(_code >> 19);
        _code &= 0x7ffff;
        if (b == 0xff)
        {
            _stacked++;
            return;
        }
        int carry = b >> 8;
        if (_buffer >= 0) _output.WriteByte(_buffer + carry);
        if (_stacked > 0)
        {
            _output.GetSpan(_stacked)[.._stacked].Fill((byte)(carry - 1));
            _output.Advance(_stacked);
            _stacked = 0;
        }
        _buffer = b & 0xff;
    }

    internal void Flush()
    {
        // The value of the interval with the most zeros at its end.
        uint t = _code + _interval - 1 & 0xffff0000;
        _code = t < _code ? t + 0x8000 : t;
        _code <<= _count;
        Emit();
        _code <<= 8;
        Emit();
        // Whatever comes next, it cannot carry any more.
        if (_buffer >= 0) _output.WriteByte(_buffer);
        for (; _stacked > 0; _stacked--) _output.WriteByte(0xff);
    }
}

/// <summary>A defect in JBIG data with the status that jbigkit has for it, which libtiff prints.</summary>
internal sealed class JbigException(int status, string message) : MagickException(message)
{
    internal string Describe() => $"Error ({status}) decoding: {(status & 0xf0) switch
    {
        0x20 => "Unexpected end of input data stream",
        0x40 => "ABORT marker segment encountered",
        0x50 => "Unknown marker segment encountered",
        0x60 => "Input data stream contains invalid data",
        0x70 => "Input data stream uses unimplemented JBIG features",
        _ => "Incremental BIE does not continue previous one",
    }}. `JBIG'";
}
