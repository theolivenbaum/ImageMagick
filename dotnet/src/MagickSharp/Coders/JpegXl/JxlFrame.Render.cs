// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.JpegXl;

/// <summary>The render pipeline: from decoded samples to the picture to show and to the frames to keep.</summary>
internal sealed partial class JxlFrame
{
    private const float SmallAlpha = 1f / (1u << 26);

    private bool NeedsBlending => Header.IsShown && (Header.HasCustomSize || Header.Blending.Mode != JxlBlendMode.Replace
        || Array.Exists(Header.ExtraBlending, static b => b.Mode != JxlBlendMode.Replace));

    /// <summary>Whether samples only pass the filters and the colour transform on their way to the image.</summary>
    private bool IsDirect => Header is { IsShown: true, Upsampling: 1, Is444: true, DcLevel: 0, CanBeReferenced: false }
        && _patches is null && _splines is null && _noise is null && !NeedsBlending && Array.TrueForAll(Header.ExtraUpsampling, static u => u == 1);

    private Image CreateImage()
        => CoderSupport.NewImage(_metadata.Width, _metadata.Height, _state.Colorspace, _metadata.AlphaChannel >= 0, _state.DataLength, 1 << 21);

    private void Replace(int plane, JxlPlane with)
    {
        _planes[plane].Release();
        _planes[plane] = with;
    }

    private Image? Render(bool display)
    {
        if (_image is not null) return _image;
        JxlFrameHeader h = Header;
        int width = _size.Width, height = _size.Height, extras = _metadata.ExtraChannels.Length, up = h.Upsampling;
        for (int c = 0; c < 3; c++)
        {
            if (h.HShift[c] != 0) Replace(c, JxlResample.UpsampleChroma(_planes[c], JxlFrameSize.DivCeil(width, 2), JxlFrameSize.DivCeil(height, 1 << h.VShift[c]), true));
            if (h.VShift[c] != 0) Replace(c, JxlResample.UpsampleChroma(_planes[c], width, JxlFrameSize.DivCeil(height, 2), false));
        }
        bool filters = JxlFilterChain.IsNeeded(h.Filter), saveBefore = h.CanBeReferenced && h.SaveBeforeColorTransform;
        bool saveAfter = h.CanBeReferenced && !h.SaveBeforeColorTransform;
        if (filters && (_patches is not null || _splines is not null || _noise is not null || up != 1 || h.DcLevel != 0 || saveBefore))
        {
            Filter(width, height);
            filters = false;
        }
        bool together = up != 1 && Array.TrueForAll(h.ExtraUpsampling, u => u == up);
        if (!together)
            for (int i = 0; i < extras; i++)
                if (h.ExtraUpsampling[i] is > 1 and int u) Upsample(3 + i, JxlFrameSize.DivCeil(_size.FullWidth, u), JxlFrameSize.DivCeil(_size.FullHeight, u), u);
        AddFeatures(width, height);
        if (up != 1)
        {
            for (int c = 0; c < (together ? 3 + extras : 3); c++) Upsample(c, width, height, up);
            (width, height) = (_size.FullWidth, _size.FullHeight);
        }
        _noise?.Apply(_planes, width, height, _size.GroupDim, _state.VisibleFrames, _state.InvisibleFrames, _correlation);

        if (h.DcLevel != 0 || saveBefore)
        {
            JxlPicture picture = new(_planes, width, height, true);
            _planes = [];
            if (h.DcLevel != 0) JxlDecoderState.Store(ref _state.DcFrames[h.DcLevel - 1], picture);
            else JxlDecoderState.Store(ref _state.References[h.SaveAsReference], picture);
            return display ? Finish(picture.Planes, width, height, false, null, true) : null;
        }
        if (!display && !saveAfter) return null;
        JxlPicture? saved = null;
        bool blends = NeedsBlending;
        if (saveAfter)
        {
            JxlPlane[] planes = new JxlPlane[3 + extras];
            for (int c = 0; c < planes.Length; c++) planes[c] = blends ? new(_metadata.Width, _metadata.Height) : new(width, height);
            saved = new(planes, blends ? _metadata.Width : width, blends ? _metadata.Height : height, false);
        }
        try
        {
            Image? image = Finish(_planes, width, height, filters, saved, display);
            if (saved is not null) JxlDecoderState.Store(ref _state.References[h.SaveAsReference], saved);
            return image;
        }
        catch
        {
            saved?.Release();
            throw;
        }
    }

    private void Upsample(int plane, int width, int height, int factor)
        => Replace(plane, JxlResample.Upsample(_planes[plane], width, height, factor, factor switch { 2 => _metadata.Upsampling2, 4 => _metadata.Upsampling4, _ => _metadata.Upsampling8 }));

    private void Filter(int width, int height)
    {
        JxlPlane[] result = [new(width, height), new(width, height), new(width, height)];
        RowParallel.ForRange(height, width * 60L, (from, to) =>
        {
            using JxlFilterChain chain = new(_planes, width, height, Header.Filter, _sigma, from);
            for (int y = from; y < to; y++) chain.CopyRow(y, result[0].Row(y), result[1].Row(y), result[2].Row(y));
        });
        for (int c = 0; c < 3; c++) Replace(c, result[c]);
    }

    private void AddFeatures(int width, int height)
    {
        if (_patches is null && _splines is null) return;
        RowParallel.ForRange(height, width * 8L, (from, to) =>
        {
            int stride = JxlPlane.Pad(width);
            float[] rented = _patches is null ? [] : ArrayPool<float>.Shared.Rent(stride * _planes.Length);
            for (int y = from; y < to; y++)
            {
                if (_patches is not null && _patches.Touches(y))
                {
                    for (int c = 0; c < _planes.Length; c++) _planes[c].Row(y)[..width].CopyTo(rented.AsSpan(c * stride));
                    _patches.AddRow(_state.References, rented, stride, width, y);
                    for (int c = 0; c < _planes.Length; c++) rented.AsSpan(c * stride, width).CopyTo(_planes[c].Row(y));
                }
                if (_splines is not null && _splines.Touches(y)) _splines.AddRow(_planes[0].Row(y)[..width], _planes[1].Row(y)[..width], _planes[2].Row(y)[..width], y);
            }
            if (rented.Length > 0) ArrayPool<float>.Shared.Return(rented);
        });
    }

    private void CheckBackground(JxlPicture? p)
    {
        if (p is null) return;
        if (p.IsXyb) throw CoderSupport.Corrupt("blending with an XYB frame");
        if (p.Width < _metadata.Width || p.Height < _metadata.Height) throw CoderSupport.Corrupt("blending with a smaller frame");
    }

    /// <summary>Colour transform, blending and output, row by row.</summary>
    private Image? Finish(JxlPlane[] planes, int width, int height, bool filters, JxlPicture? saved, bool display)
    {
        bool blends = NeedsBlending;
        JxlPlane?[] below = new JxlPlane?[planes.Length];
        JxlPatchBlending[] modes = new JxlPatchBlending[planes.Length - 2];
        if (blends)
        {
            if (_metadata.IsXyb && !_state.Color.IsOriginal) throw CoderSupport.Corrupt("blending in an unsupported color space");
            CheckBackground(_state.References[Header.Blending.Source]);
            for (int c = 0; c < planes.Length; c++)
            {
                JxlPicture? p = _state.References[c < 3 ? Header.Blending.Source : Header.ExtraBlending[c - 3].Source];
                CheckBackground(p);
                below[c] = p?.Planes[c];
            }
            modes[0] = JxlPatchBlending.From(Header.Blending);
            for (int i = 1; i < modes.Length; i++) modes[i] = JxlPatchBlending.From(Header.ExtraBlending[i - 1]);
        }
        int fullWidth = blends ? _metadata.Width : width, fullHeight = blends ? _metadata.Height : height;
        Image? image = display ? CreateImage() : null;
        int[] spots = [.. Enumerable.Range(0, _metadata.ExtraChannels.Length).Where(i => _metadata.ExtraChannels[i].Type == JxlExtraChannelType.SpotColor)];
        try
        {
            RowParallel.ForRange(fullHeight, fullWidth * (filters ? 80L : 20L), (from, to) =>
            {
                int stride = Math.Max(JxlPlane.Pad(width), JxlPlane.Pad(fullWidth)), channels = planes.Length;
                float[] rented = ArrayPool<float>.Shared.Rent(stride * channels * 2);
                Span<float> own = rented.AsSpan(0, stride * channels), canvas = rented.AsSpan(stride * channels, stride * channels);
                int offsetY = blends ? Header.Y0 : 0, offsetX = blends ? Header.X0 : 0;
                JxlBlender? blender = blends ? new(_metadata.ExtraChannels) : null;
                JxlFilterChain? chain = null;
                for (int y = from; y < to; y++)
                {
                    long at = (long)y - offsetY;
                    bool linear = false, covered = at >= 0 && at < height;
                    if (covered)
                    {
                        if (filters)
                        {
                            chain ??= new(planes, width, height, Header.Filter, _sigma, (int)at);
                            chain.CopyRow((int)at, own, own[stride..], own[(2 * stride)..]);
                        }
                        for (int c = filters ? 3 : 0; c < channels; c++) planes[c].Row((int)at)[..JxlPlane.Pad(width)].CopyTo(own[(c * stride)..]);
                        linear = TransformColors(own, stride);
                    }
                    Span<float> row = own;
                    if (blends)
                    {
                        if (linear) JxlColor.FromLinear(_state.Color, own[..stride], own.Slice(stride, stride), own.Slice(2 * stride, stride));
                        linear = false;
                        for (int c = 0; c < channels; c++)
                        {
                            Span<float> o = canvas.Slice(c * stride, stride);
                            if (below[c] is { } p) p.Row(y)[..fullWidth].CopyTo(o);
                            else o.Clear();
                        }
                        long left = Math.Max(0, offsetX), n = Math.Min((long)offsetX + width, fullWidth) - left;
                        if (covered && n > 0) blender!.Blend(canvas[(int)left..], own[(int)(left - offsetX)..], canvas[(int)left..], stride, (int)n, modes);
                        row = canvas;
                    }
                    Span<float> r = row[..stride], g = row.Slice(stride, stride), b = row.Slice(2 * stride, stride);
                    if (saved is not null)
                    {
                        if (linear) JxlColor.FromLinear(_state.Color, r, g, b);
                        linear = false;
                        for (int c = 0; c < channels; c++) row.Slice(c * stride, fullWidth).CopyTo(saved.Planes[c].Row(y));
                    }
                    if (image is null) continue;
                    foreach (int i in spots) AddSpot(_metadata.ExtraChannels[i].SpotColor, row, stride, row.Slice((3 + i) * stride, stride));
                    if (linear) JxlColor.FromLinear(_state.Color, r, g, b);
                    Write(image, y, 0, fullWidth, r, g, b, _metadata.AlphaChannel is >= 0 and int a ? row.Slice((3 + a) * stride, stride) : default);
                }
                chain?.Dispose();
                ArrayPool<float>.Shared.Return(rented);
            });
            return image;
        }
        catch
        {
            image?.Dispose();
            throw;
        }
    }

    /// <summary>To RGB. True when the result is linear light, which still needs the transfer function.</summary>
    private bool TransformColors(Span<float> row, int stride)
    {
        Span<float> a = row[..stride], b = row.Slice(stride, stride), c = row.Slice(2 * stride, stride);
        if (Header.Transform == JxlColorTransform.YCbCr) JxlColor.YCbCrToRgb(a, b, c);
        if (Header.Transform != JxlColorTransform.Xyb) return false;
        JxlColor.XybToLinear(_state.Color, a, b, c);
        return true;
    }

    private static void AddSpot(float[] color, Span<float> row, int stride, ReadOnlySpan<float> spot)
    {
        for (int c = 0; c < 3; c++)
        {
            Span<float> o = row.Slice(c * stride, stride);
            for (int x = 0; x < o.Length; x++)
            {
                float mix = color[3] * spot[x];
                o[x] = mix * color[c] + (1f - mix) * o[x];
            }
        }
    }

    /// <summary>A decoded modular group straight to the image.</summary>
    private void ToImage(JxlModularImage source, int x0, int y0)
    {
        JxlFrameHeader h = Header;
        int width = source.Channels[0].Width, stride = JxlPlane.Pad(width), channels = source.Channels.Count, alphaIndex = _metadata.AlphaChannel;
        float[] rented = ArrayPool<float>.Shared.Rent(stride * 4);
        Span<float> row = rented.AsSpan(0, stride * 4), r = row[..stride], g = row.Slice(stride, stride), b = row.Slice(2 * stride, stride), a = row.Slice(3 * stride, stride);
        for (int y = 0; y < source.Channels[0].Height; y++)
        {
            for (int i = 0; i < _modularColors; i++)
            {
                int plane = h.Transform == JxlColorTransform.Xyb && i < 2 ? 1 - i : i;
                ConvertRow(source.Channels[i].Row(y), plane == 2 && h.Transform == JxlColorTransform.Xyb ? source.Channels[0].Row(y) : default, row.Slice(plane * stride, width), plane);
            }
            if (_modularColors == 1 && _image!.ColorChannels > 1)
            {
                r.CopyTo(g);
                r.CopyTo(b);
            }
            if (TransformColors(row, stride)) JxlColor.FromLinear(_state.Color, r, g, b);
            if (alphaIndex >= 0) ConvertRow(source.Channels[_modularColors + alphaIndex].Row(y), default, a[..width], 3 + alphaIndex);
            Write(_image!, y0 + y, x0, width, r, g, b, alphaIndex >= 0 ? a : default);
        }
        ArrayPool<float>.Shared.Return(rented);
    }

    /// <summary>Undoes premultiplication, rounds to the depth of the output and stores. Changes the rows.</summary>
    private void Write(Image image, int y, int x0, int width, Span<float> r, Span<float> g, Span<float> b, Span<float> a)
    {
        int padded = JxlPlane.Pad(width), channels = image.Channels;
        r = r[..padded];
        g = g[..padded];
        b = b[..padded];
        bool gray = image.ColorChannels == 1;
        if (!a.IsEmpty)
        {
            a = a[..padded];
            if (_metadata.ExtraChannels[_metadata.AlphaChannel].IsPremultiplied)
            {
                for (int x = 0; x < padded; x += 16)
                {
                    Vector512<float> m = Vector512<float>.One / Vector512.MaxNative(Vector512.Create(SmallAlpha), Vector512.Create<float>(a[x..]));
                    (Vector512.Create<float>(r[x..]) * m).CopyTo(r[x..]);
                    (Vector512.Create<float>(g[x..]) * m).CopyTo(g[x..]);
                    (Vector512.Create<float>(b[x..]) * m).CopyTo(b[x..]);
                }
            }
            Quantize(a);
        }
        Quantize(r);
        Span<float> o = image.MutableRow(y).Slice(x0 * channels, width * channels);
        if (gray)
        {
            if (a.IsEmpty) r[..width].CopyTo(o);
            else for (int x = 0; x < width; x++) (o[2 * x], o[2 * x + 1]) = (r[x], a[x]);
            return;
        }
        Quantize(g);
        Quantize(b);
        if (a.IsEmpty) Interleave3(r, g, b, o);
        else Interleave4(r, g, b, a, o);
    }

    private void Quantize(Span<float> row)
    {
        if (_state.MaxSample == 0)
        {
            for (; row.Length >= 16; row = row[16..]) (Vector512.Create<float>(row) * Vector512.Create((float)Quantum.Range)).CopyTo(row);
            return;
        }
        Vector512<float> max = Vector512.Create((float)_state.MaxSample), back = Vector512.Create((float)(65535 / _state.MaxSample));
        for (; row.Length >= 16; row = row[16..])
        {
            Vector512<float> v = Vector512.MinNative(Vector512.MaxNative(Vector512.Create<float>(row), Vector512<float>.Zero), Vector512<float>.One) * max;
            (Vector512.Round(v) * back).CopyTo(row);
        }
    }

    private static void Interleave3(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<float> o)
    {
        if (Avx512F.IsSupported)
        {
            // Two steps for each third: red and green, then blue.
            Vector512<int> i0 = Vector512.Create(0, 16, 0, 1, 17, 0, 2, 18, 0, 3, 19, 0, 4, 20, 0, 5), j0 = Vector512.Create(0, 1, 16, 3, 4, 17, 6, 7, 18, 9, 10, 19, 12, 13, 20, 15);
            Vector512<int> i1 = Vector512.Create(21, 0, 6, 22, 0, 7, 23, 0, 8, 24, 0, 9, 25, 0, 10, 26), j1 = Vector512.Create(0, 21, 2, 3, 22, 5, 6, 23, 8, 9, 24, 11, 12, 25, 14, 15);
            Vector512<int> i2 = Vector512.Create(0, 11, 27, 0, 12, 28, 0, 13, 29, 0, 14, 30, 0, 15, 31, 0), j2 = Vector512.Create(26, 1, 2, 27, 4, 5, 28, 7, 8, 29, 10, 11, 30, 13, 14, 31);
            while (o.Length >= 48)
            {
                Vector512<float> x = Vector512.Create(r), y = Vector512.Create(g), z = Vector512.Create(b);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, i0, y), j0, z).CopyTo(o);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, i1, y), j1, z).CopyTo(o[16..]);
                Avx512F.PermuteVar16x32x2(Avx512F.PermuteVar16x32x2(x, i2, y), j2, z).CopyTo(o[32..]);
                r = r[16..];
                g = g[16..];
                b = b[16..];
                o = o[48..];
            }
        }
        for (int x = 0; o.Length >= 3; x++, o = o[3..]) (o[0], o[1], o[2]) = (r[x], g[x], b[x]);
    }

    private static void Interleave4(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, ReadOnlySpan<float> a, Span<float> o)
    {
        while (o.Length >= 16 && Sse.IsSupported)
        {
            Vector128<float> x = Vector128.Create(r), y = Vector128.Create(g), z = Vector128.Create(b), w = Vector128.Create(a);
            Vector128<float> xy = Sse.UnpackLow(x, y), zw = Sse.UnpackLow(z, w), xy2 = Sse.UnpackHigh(x, y), zw2 = Sse.UnpackHigh(z, w);
            Sse.MoveLowToHigh(xy, zw).CopyTo(o);
            Sse.MoveHighToLow(zw, xy).CopyTo(o[4..]);
            Sse.MoveLowToHigh(xy2, zw2).CopyTo(o[8..]);
            Sse.MoveHighToLow(zw2, xy2).CopyTo(o[12..]);
            r = r[4..];
            g = g[4..];
            b = b[4..];
            a = a[4..];
            o = o[16..];
        }
        for (int x = 0; o.Length >= 4; x++, o = o[4..]) (o[0], o[1], o[2], o[3]) = (r[x], g[x], b[x], a[x]);
    }
}
