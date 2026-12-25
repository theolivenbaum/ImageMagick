// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>What the frames of a file share.</summary>
internal sealed class JxlDecoderState(JxlMetadata metadata, JxlOutputColor color)
{
    internal readonly JxlMetadata Metadata = metadata;
    internal readonly JxlOutputColor Color = color;
    internal readonly JxlPicture?[] References = new JxlPicture?[4];
    internal readonly JxlPicture?[] DcFrames = new JxlPicture?[4];
    internal uint VisibleFrames, InvisibleFrames;
    /// <summary>Decoded samples are integers up to this, or unlimited floats when it is zero.</summary>
    internal int MaxSample;
    internal long DataLength;
    /// <summary>Of the images to make.</summary>
    internal Colorspace Colorspace;

    internal static void Store(ref JxlPicture? slot, JxlPicture? picture)
    {
        slot?.Release();
        slot = picture;
    }

    internal void Release()
    {
        foreach (ref JxlPicture? p in References.AsSpan()) Store(ref p, null);
        foreach (ref JxlPicture? p in DcFrames.AsSpan()) Store(ref p, null);
    }
}

/// <summary>FrameDecoder: reads one frame and renders it.</summary>
internal sealed partial class JxlFrame
{
    private readonly JxlDecoderState _state;
    private readonly JxlMetadata _metadata;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly int[] _offsets, _sizes;
    internal readonly JxlFrameHeader Header;
    private readonly JxlFrameSize _size;
    /// <summary>Position of the first byte after the frame.</summary>
    internal readonly long End;

    private JxlPlane[] _planes = [];
    private JxlPatches? _patches;
    private JxlSplines? _splines;
    private JxlNoise? _noise;
    private readonly float[] _dcQuants = [1f / 4096, 1f / 512, 1f / 256];
    private JxlCorrelation _correlation = new();
    private JxlPlane? _sigma = null;

    // Modular part.
    private JxlTree? _tree;
    private JxlModularImage _full = null!;
    private JxlTransform? _groupTransform;
    private bool _useFull = true;
    private readonly bool _modularColor;
    private readonly int _modularColors;

    /// <summary>Output of the direct way: groups go to the image without passing through planes.</summary>
    private Image? _image;

    internal JxlFrame(JxlDecoderState state, ReadOnlyMemory<byte> data, long position, bool preview)
    {
        (_state, _metadata, _data) = (state, state.Metadata, data);
        if (position >= data.Length) throw CoderSupport.Truncated();
        JxlBitReader br = new(data.Span[(int)position..]);
        Header = JxlFrameHeader.Read(ref br, _metadata, preview);
        JxlFrameHeader h = Header;
        int width = h.Width, height = h.Height;
        if (h.DcLevel > 0) (width, height) = (JxlFrameSize.DivCeil(width, 1 << 3 * h.DcLevel), JxlFrameSize.DivCeil(height, 1 << 3 * h.DcLevel));
        _size = new(width, height, h.GroupSizeShift, h.MaxHShift, h.MaxVShift, h.IsModular, h.Upsampling);
        if (!h.IsModular && !h.Is444 && !h.Has(JxlFrameFlags.SkipDcSmoothing)) throw CoderSupport.Corrupt("smoothing of subsampled frames");
        _modularColor = h.IsModular;
        _modularColors = !h.IsModular ? 0 : _metadata.Color.IsGray && h.Transform == JxlColorTransform.None ? 1 : 3;

        int count = _size.Groups == 1 && h.Passes == 1 ? 1 : 2 + _size.DcGroups + _size.Groups * h.Passes;
        (_offsets, _sizes) = ReadToc(ref br, count);
        long start = position + br.BitsConsumed / 8, at = start;
        int[] order = _offsets;
        long[] starts = new long[count];
        int[] sizes = new int[count];
        for (int i = 0; i < count; i++)
        {
            starts[i] = at;
            sizes[i] = _sizes[i];
            at += _sizes[i];
        }
        End = at;
        if (at > data.Length) throw CoderSupport.Truncated();
        // Sections lie in the file in the order of the table; the permutation says which one a place holds.
        int[] offsets = new int[count], lengths = new int[count];
        for (int i = 0; i < count; i++) (offsets[i], lengths[i]) = ((int)starts[order[i]], sizes[order[i]]);
        (_offsets, _sizes) = (offsets, lengths);
    }

    /// <summary>ReadToc(): for each section its place in the file, and the sizes in the order of the file.</summary>
    private static (int[] Order, int[] Sizes) ReadToc(ref JxlBitReader br, int count)
    {
        if (count > 65536) throw CoderSupport.Corrupt("too many sections");
        int[] order = new int[count], sizes = new int[count];
        for (int i = 0; i < count; i++) order[i] = i;
        bool permuted = br.Bool();
        Budget(ref br, count);
        if (permuted) DecodePermutation(ref br, 0, count, order);
        br.JumpToByteBoundary();
        Budget(ref br, count);
        for (int i = 0; i < count; i++) sizes[i] = (int)br.U32(0, 10, 1024, 14, 17408, 22, 4211712, 30);
        br.JumpToByteBoundary();
        br.Check();
        return (order, sizes);

        static void Budget(ref JxlBitReader br, int count)
        {
            if (br.TotalBits - br.BitsConsumed < count * 12L) throw CoderSupport.Truncated();
        }
    }

    // ---- Permutations ----

    internal static int OrderContext(uint value) => Math.Min(BitOperations.Log2(value) + (value == 0 ? 0 : 1), 7);

    internal static void DecodePermutation(ref JxlBitReader br, int skip, int size, int[] order)
    {
        JxlHistograms code = JxlHistograms.Decode(ref br, 8);
        JxlSymbolReader reader = new(code, ref br);
        ReadPermutation(ref br, ref reader, skip, size, order);
        reader.Finish();
    }

    internal static void ReadPermutation(ref JxlBitReader br, ref JxlSymbolReader reader, int skip, int size, int[] order)
    {
        uint count = reader.Read(OrderContext((uint)size), ref br);
        if (count > size - skip) throw CoderSupport.Corrupt("permutation");
        int end = (int)count + skip;
        int[] lehmer = new int[size];
        uint last = 0;
        for (int i = skip; i < end; i++)
        {
            last = reader.Read(OrderContext(last), ref br);
            if (last >= size - i) throw CoderSupport.Corrupt("permutation");
            lehmer[i] = (int)last;
        }
        // Takes the n-th of the numbers that are left, with a Fenwick tree of their counts.
        int log = JxlUintConfig.CeilLog2(size), padded = 1 << log;
        int[] tree = new int[padded];
        for (int i = 0; i < padded; i++) tree[i] = i + 1 & ~i;
        for (int i = 0; i < size; i++)
        {
            int rank = lehmer[i] + 1, bit = padded, next = 0;
            for (int b = 0; b <= log; b++)
            {
                int candidate = next + bit;
                bit >>= 1;
                if (candidate <= padded && tree[candidate - 1] < rank)
                {
                    next = candidate;
                    rank -= tree[candidate - 1];
                }
            }
            order[i] = next;
            for (next++; next <= padded; next += next & -next) tree[next - 1]--;
        }
    }

    // ---- Decoding ----

    private JxlBitReader Section(int index) => new(_data.Span.Slice(_offsets[index], _sizes[index]));

    /// <summary>Reads the frame. Returns the picture to show, or null when the frame is not for show.</summary>
    internal Image? Decode(bool display)
    {
        try
        {
            int groups = _size.Groups, dcGroups = _size.DcGroups;
            if (groups == 1 && Header.Passes == 1)
            {
                JxlBitReader br = Section(0);
                DecodeDcGlobal(ref br);
                Allocate(display);
                DecodeDcGroup(ref br, 0);
                FinishDc();
                DecodeAcGlobal(ref br);
                DecodeGroupInOne(ref br);
                br.Check();
            }
            else
            {
                JxlBitReader br = Section(0);
                DecodeDcGlobal(ref br);
                br.Check();
                Allocate(display);
                RowParallel.For(dcGroups, (long)_size.GroupDim * _size.GroupDim * 16, i =>
                {
                    JxlBitReader br = Section(1 + i);
                    DecodeDcGroup(ref br, i);
                    br.Check();
                });
                FinishDc();
                br = Section(1 + dcGroups);
                DecodeAcGlobal(ref br);
                br.Check();
                RowParallel.For(groups, (long)_size.GroupDim * _size.GroupDim * 16, DecodeGroup);
            }
            if (_useFull && _full.Channels.Count > 0) FinishModular();
            return Render(display);
        }
        catch
        {
            _image?.Dispose();
            throw;
        }
        finally
        {
            foreach (JxlPlane p in _planes) p.Release();
            _sigma?.Release();
            _full?.Release();
            ReleaseVarDct();
        }
    }

    private void DecodeDcGlobal(ref JxlBitReader br)
    {
        JxlFrameHeader h = Header;
        JxlExtraChannel[] extras = _metadata.ExtraChannels;
        if (h.Has(JxlFrameFlags.Patches))
        {
            _patches = new(ref br, _size.WidthPadded, _size.HeightPadded, extras, _state.References);
            if (_patches.UsesExtraChannels && h.Upsampling != 1 && Array.Exists(h.ExtraUpsampling, u => u != h.Upsampling))
                throw CoderSupport.Corrupt("patches in extra channels of another size");
        }
        if (h.Has(JxlFrameFlags.Splines)) _splines = new(ref br, (long)_size.Width * _size.Height);
        if (h.Has(JxlFrameFlags.Noise)) _noise = new(ref br);
        if (!br.Bool())
            foreach (ref float q in _dcQuants.AsSpan())
            {
                q = br.F16() * (1f / 128);
                if (q < 1e-8f) throw CoderSupport.Corrupt("quantisation");
            }
        if (!h.IsModular) DecodeVarDctGlobal(ref br);
        _splines?.Prepare(_size.FullWidth, _size.FullHeight, _correlation);
        DecodeModularGlobal(ref br);
    }

    private void DecodeModularGlobal(ref JxlBitReader br)
    {
        JxlFrameHeader h = Header;
        JxlExtraChannel[] extras = _metadata.ExtraChannels;
        if (br.Bool())
            _tree = JxlTree.Decode(ref br, 1024 + (long)_size.Width * _size.Height * ((_metadata.Color.IsGray && h.Transform == JxlColorTransform.None ? 1 : 3) + extras.Length) / 16);
        br.Check();
        if (_modularColor && h.Transform != JxlColorTransform.Xyb && _metadata.Depth.Bits >= 32 && !_metadata.Depth.IsFloat) throw CoderSupport.Corrupt("bit depth");
        _full = new(_metadata.Depth.Bits);
        for (int c = 0; c < _modularColors; c++)
        {
            int hs = h.Transform == JxlColorTransform.YCbCr ? h.HShift[c] : 0, vs = h.Transform == JxlColorTransform.YCbCr ? h.VShift[c] : 0;
            _full.Channels.Add(new(JxlFrameSize.DivCeil(_size.Width, 1 << hs), JxlFrameSize.DivCeil(_size.Height, 1 << vs), hs, vs));
        }
        for (int i = 0; i < extras.Length; i++)
        {
            int up = h.ExtraUpsampling[i], shift = BitOperations.Log2((uint)up) - BitOperations.Log2((uint)h.Upsampling);
            _full.Channels.Add(new(JxlFrameSize.DivCeil(_size.FullWidth, up), JxlFrameSize.DivCeil(_size.FullHeight, up), shift, shift));
        }
        bool sameShift = _full.Channels.TrueForAll(c => c.HShift == _full.Channels[0].HShift && c.VShift == _full.Channels[0].VShift);
        _full.Decode(ref br, 0, _tree, _size.GroupDim, _size.GroupDim);
        bool something = false;
        for (int c = _full.MetaChannels; c < _full.Channels.Count; c++)
            something |= _full.Channels[c].Width <= _size.GroupDim && _full.Channels[c].Height <= _size.GroupDim;
        if (something || !sameShift) return;
        // One transform of the colours can wait for the groups, which then need no picture of integers.
        if (_full.Transforms.Count == 1 && _full.Transforms[0].Kind == JxlTransformKind.Colors)
        {
            _groupTransform = _full.Transforms[0];
            _full.Transforms.Clear();
        }
        _useFull = _full.Transforms.Count > 0;
    }

    /// <summary>Makes room for the samples, once the start of the data turned out to be sound.</summary>
    private void Allocate(bool display)
    {
        JxlFrameHeader h = Header;
        if (_modularColor || _metadata.ExtraChannels.Length > 0)
        {
            if (_useFull)
                foreach (JxlChannel c in _full.Channels)
                    if (c.Data.Length == 0) c.Allocate(clear: true);
        }
        if (display && !_useFull && _modularColor && IsDirect && !JxlFilterChain.IsNeeded(h.Filter))
        {
            _image = CreateImage();
            return;
        }
        int extras = _metadata.ExtraChannels.Length;
        _planes = new JxlPlane[3 + extras];
        for (int c = 0; c < _planes.Length; c++)
        {
            int width, height;
            if (c < 3)
            {
                (width, height) = _modularColor
                    ? (JxlFrameSize.DivCeil(_size.Width, 1 << h.HShift[c]), JxlFrameSize.DivCeil(_size.Height, 1 << h.VShift[c]))
                    : (_size.BlocksX * 8 >> h.HShift[c], _size.BlocksY * 8 >> h.VShift[c]);
            }
            else (width, height) = (JxlFrameSize.DivCeil(_size.FullWidth, h.ExtraUpsampling[c - 3]), JxlFrameSize.DivCeil(_size.FullHeight, h.ExtraUpsampling[c - 3]));
            _planes[c] = new(width, height);
        }
    }

    private void DecodeDcGroup(ref JxlBitReader br, int group)
    {
        if (!Header.IsModular && !Header.Has(JxlFrameFlags.UseDcFrame)) DecodeVarDctDc(ref br, group);
        int x = group % _size.DcGroupsX, y = group / _size.DcGroupsX;
        DecodeModularGroup(ref br, x * _size.DcGroupDim, y * _size.DcGroupDim, _size.DcGroupDim, 3, 1000, 1 + _size.DcGroups + group);
        if (!Header.IsModular) DecodeAcMetadata(ref br, group);
    }

    private void FinishDc()
    {
        if (!Header.IsModular) FinishVarDctDc();
    }

    private void DecodeAcGlobal(ref JxlBitReader br)
    {
        if (!Header.IsModular) DecodeVarDctAcGlobal(ref br);
    }

    private void DecodeGroupInOne(ref JxlBitReader br)
    {
        if (!Header.IsModular)
        {
            using JxlGroupDecoder decoder = new(this);
            decoder.Decode(ref br, 0, 0);
            decoder.Finish(0);
        }
        DecodeModularPass(ref br, 0, 0);
    }

    private void DecodeGroup(int group)
    {
        using JxlGroupDecoder? decoder = Header.IsModular ? null : new(this);
        for (int pass = 0; pass < Header.Passes; pass++)
        {
            JxlBitReader br = Section(2 + _size.DcGroups + pass * _size.Groups + group);
            decoder?.Decode(ref br, group, pass);
            DecodeModularPass(ref br, group, pass);
            br.Check();
        }
        decoder?.Finish(group);
    }

    private void DecodeModularPass(ref JxlBitReader br, int group, int pass)
    {
        (int min, int max) = Header.DownsamplingBracket(pass);
        int x = group % _size.GroupsX, y = group / _size.GroupsX;
        DecodeModularGroup(ref br, x * _size.GroupDim, y * _size.GroupDim, _size.GroupDim, min, max, 1 + 3 * _size.DcGroups + 17 + pass * _size.Groups + group);
    }

    private void DecodeModularGroup(ref JxlBitReader br, int x0, int y0, int dim, int minShift, int maxShift, int stream)
    {
        int first = _full.MetaChannels;
        while (first < _full.Channels.Count && _full.Channels[first].Width <= _size.GroupDim && _full.Channels[first].Height <= _size.GroupDim) first++;
        JxlModularImage image = new(_full.BitDepth);
        List<int> targets = [];
        for (int i = first; i < _full.Channels.Count; i++)
        {
            JxlChannel c = _full.Channels[i];
            int shift = Math.Min(c.HShift, c.VShift);
            if (shift > maxShift || shift < minShift) continue;
            int w = Math.Min(dim >> c.HShift, c.Width - (x0 >> c.HShift)), h = Math.Min(dim >> c.VShift, c.Height - (y0 >> c.VShift));
            if (w <= 0 || h <= 0) continue;
            image.Channels.Add(new(w, h, c.HShift, c.VShift));
            targets.Add(i);
        }
        if (image.Channels.Count == 0) return;
        try
        {
            image.Decode(ref br, stream, _tree);
            // Another task may render: do not wait for a damaged section to be noticed later.
            br.Check();
            image.UndoTransforms(false);
            if (!_useFull)
            {
                _groupTransform?.Undo(image, false);
                ToPlanes(image, x0, y0, 0, 0, dim, dim);
                return;
            }
            for (int i = 0; i < targets.Count; i++)
            {
                JxlChannel from = image.Channels[i], to = _full.Channels[targets[i]];
                for (int y = 0; y < from.Height; y++) from.Row(y).CopyTo(to.Row((y0 >> to.VShift) + y)[(x0 >> to.HShift)..]);
            }
        }
        finally
        {
            image.Release();
        }
    }

    private void FinishModular()
    {
        _full.UndoTransforms(true);
        int rows = Math.Min(64, _size.GroupDim), stripes = JxlFrameSize.DivCeil(_size.Height, rows);
        RowParallel.For(stripes, (long)_size.Width * rows * _full.Channels.Count, i => ToPlanes(_full, 0, i * rows, 0, i * rows, _size.Width, rows));
        _full.Release();
    }

    /// <summary>
    /// ModularImageToDecodedRect(): integers to samples, for the area from (x0, y0) of the frame, which starts at (sx, sy) in the image.
    /// </summary>
    private void ToPlanes(JxlModularImage image, int x0, int y0, int sx, int sy, int width, int height)
    {
        JxlFrameHeader h = Header;
        if (image.Channels.Count != _modularColors + _metadata.ExtraChannels.Length) throw CoderSupport.Corrupt("channels");
        if (_image is not null)
        {
            ToImage(image, x0, y0);
            return;
        }
        for (int i = 0; i < image.Channels.Count; i++)
        {
            JxlChannel c = image.Channels[i];
            int plane = i;
            if (i >= _modularColors) plane = 3 + i - _modularColors;
            else if (h.Transform == JxlColorTransform.Xyb && i < 2) plane = 1 - i;
            JxlPlane target = _planes[plane];
            int left = x0 >> c.HShift, fromX = sx >> c.HShift, fromY = sy >> c.VShift;
            int top = y0 >> c.VShift, w = Math.Min(JxlFrameSize.DivCeil(width, 1 << c.HShift), c.Width - fromX), n = Math.Min(JxlFrameSize.DivCeil(height, 1 << c.VShift), c.Height - fromY);
            if (left + w > target.Width || top + n > target.Height) throw CoderSupport.Corrupt("channel size");
            if (w <= 0 || n <= 0) continue;
            for (int y = 0; y < n; y++)
            {
                Span<int> row = c.Row(fromY + y).Slice(fromX, w);
                Span<float> o = target.Row(top + y).Slice(left, w);
                ConvertRow(row, plane == 2 && _modularColors == 3 && h.Transform == JxlColorTransform.Xyb ? image.Channels[0].Row(fromY + y).Slice(fromX, w) : default, o, plane);
            }
        }
        if (_modularColors != 1) return;
        for (int y = 0; y < Math.Min(height, _size.Height - y0); y++)
        {
            Span<float> row = _planes[0].Row(y0 + y);
            row.CopyTo(_planes[1].Row(y0 + y));
            row.CopyTo(_planes[2].Row(y0 + y));
        }
    }

    /// <summary>One row of integers of a channel to samples in 0..1 (or XYB).</summary>
    private void ConvertRow(ReadOnlySpan<int> row, ReadOnlySpan<int> luma, Span<float> o, int plane)
    {
        bool color = plane < 3, xyb = color && Header.Transform == JxlColorTransform.Xyb;
        JxlBitDepth depth = color ? _metadata.Depth : _metadata.ExtraChannels[plane - 3].Depth;
        if (!xyb && depth.IsFloat)
        {
            ToFloat(row, o, depth);
            return;
        }
        double factor = xyb ? _dcQuants[plane] : 1.0 / ((1u << depth.Bits) - 1);
        if (!luma.IsEmpty)
        {
            for (int x = 0; x < o.Length; x++) o[x] = (row[x] + luma[x]) * (float)factor;
            return;
        }
        if (_full.BitDepth >= 23 && !xyb)
        {
            for (int x = 0; x < o.Length; x++) o[x] = (float)(row[x] * factor);
            return;
        }
        Vector512<float> f = Vector512.Create((float)factor);
        while (o.Length >= 16)
        {
            (Vector512.ConvertToSingle(Vector512.Create(row)) * f).CopyTo(o);
            row = row[16..];
            o = o[16..];
        }
        for (int x = 0; x < o.Length; x++) o[x] = row[x] * (float)factor;
    }

    /// <summary>int_to_float(): the bits of a float of any precision.</summary>
    private static void ToFloat(ReadOnlySpan<int> row, Span<float> o, JxlBitDepth depth)
    {
        if (depth.Bits == 32)
        {
            for (int x = 0; x < o.Length; x++) o[x] = BitConverter.Int32BitsToSingle(row[x]);
            return;
        }
        int bias = (1 << depth.ExponentBits - 1) - 1, sign = depth.Bits - 1, mantissaBits = depth.Bits - depth.ExponentBits - 1, shift = 23 - mantissaBits;
        for (int x = 0; x < o.Length; x++)
        {
            uint f = (uint)row[x], negative = (f >> sign) != 0 ? 0x80000000u : 0;
            f &= (1u << sign) - 1;
            if (f == 0)
            {
                o[x] = BitConverter.UInt32BitsToSingle(negative);
                continue;
            }
            int exponent = (int)(f >> mantissaBits), mantissa = (int)(f & (1u << mantissaBits) - 1) << shift;
            if (exponent == 0 && depth.ExponentBits < 8)
            {
                while ((mantissa & 0x800000) == 0)
                {
                    mantissa <<= 1;
                    exponent--;
                }
                exponent++;
                mantissa &= 0x7fffff;
            }
            o[x] = BitConverter.UInt32BitsToSingle(negative | (uint)(exponent - bias + 127) << 23 | (uint)mantissa);
        }
    }
}
