// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using MagickSharp.Icc;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Encodes a picture as one frame (EncodeFrame() in enc_frame.cc).</summary>
internal static class JxlFrameEncoder
{
    internal static void Encode(JxlBitWriter w, JxlMetadata m, JxlFrameHeader h, JxlEncoderSettings settings, Image image, IccProfile? profile)
    {
        h.IsModular = settings.IsLossless;
        h.Transform = m.IsXyb ? JxlColorTransform.Xyb : JxlColorTransform.None;
        JxlFrameSize size = new(image.Width, image.Height, h.GroupSizeShift, 0, 0, h.IsModular, 1);
        using JxlModularEncoder modular = new(settings, size, h.IsModular);
        using JxlVarDctEncoder? lossy = h.IsModular ? null : new(settings, size, modular, h);
        if (h.IsModular)
        {
            h.Filter.Gaborish = false;
            h.Filter.EpfIterations = 0;
        }
        else lossy!.Analyze(image, profile, m);
        int depth = m.Depth.Bits, colors = h.IsModular ? image.ColorChannels : 0;
        if (colors > 0 || image.HasAlpha) modular.AddPicture(Samples(image, colors, m.Depth), colors, depth, m.Depth.IsFloat);
        modular.Prepare();
        if (h.Has(JxlFrameFlags.UseDcFrame)) EncodeLowFrequencies(w, m, settings, lossy!, size);
        Write(w, m, h, size, modular, lossy);
    }

    /// <summary>A frame without transforms for the lowest frequencies of the next: takes fewer bits at low quality.</summary>
    private static void EncodeLowFrequencies(JxlBitWriter w, JxlMetadata m, JxlEncoderSettings settings, JxlVarDctEncoder lossy, JxlFrameSize full)
    {
        JxlFrameHeader h = new() { Type = JxlFrameType.Dc, DcLevel = 1, IsModular = true, IsLast = false, Transform = JxlColorTransform.Xyb };
        h.Filter.Gaborish = false;
        h.Filter.EpfIterations = 0;
        JxlFrameSize size = new(full.BlocksX, full.BlocksY, h.GroupSizeShift, 0, 0, true, 1);
        using JxlModularEncoder modular = new(settings with { Distance = Math.Max(0.01f, settings.Distance * 0.03f) }, size, true);
        modular.AddLowFrequencies(lossy.LowFrequencies, m.ExtraChannels.Length, m.Depth.Bits);
        modular.Prepare();
        Write(w, m, h, size, modular, null);
    }

    private static void Write(JxlBitWriter w, JxlMetadata m, JxlFrameHeader h, JxlFrameSize size, JxlModularEncoder modular, JxlVarDctEncoder? lossy)
    {
        JxlHeaderWriter.Write(w, h, m);
        bool single = size.Groups == 1;
        JxlBitWriter[] sections = new JxlBitWriter[single ? 1 : 2 + size.DcGroups + size.Groups];
        foreach (ref JxlBitWriter s in sections.AsSpan()) s = new();
        try
        {
            if (h.Type == JxlFrameType.Dc) JxlModularEncoder.WriteLowSteps(sections[0]);
            else sections[0].Write(true);
            lossy?.WriteGlobal(sections[0]);
            modular.WriteGlobal(sections[0]);
            modular.WriteStream(0, sections[0]);
            RowParallel.For(size.DcGroups, single ? 0 : 1L << 20, i =>
            {
                JxlBitWriter s = sections[single ? 0 : 1 + i];
                lossy?.WriteLowGroup(s, i);
                modular.WriteStream(modular.ModularDc(i), s);
                lossy?.WriteMetadata(s, i);
            });
            lossy?.WriteCoefficientsGlobal(sections[single ? 0 : 1 + size.DcGroups]);
            RowParallel.For(size.Groups, single ? 0 : 1L << 18, i =>
            {
                JxlBitWriter s = sections[single ? 0 : 2 + size.DcGroups + i];
                lossy?.WriteGroup(s, i);
                modular.WriteStream(modular.ModularAc(i), s);
            });
            foreach (JxlBitWriter s in sections) s.Align();
            JxlHeaderWriter.WriteToc(w, sections);
            foreach (JxlBitWriter s in sections) w.Append(s.Written);
        }
        finally
        {
            foreach (JxlBitWriter s in sections) s.Dispose();
        }
    }

    /// <summary>The samples of the colours, if any, and of alpha, as whole numbers.</summary>
    private static JxlModularImage Samples(Image image, int colors, JxlBitDepth depth)
    {
        JxlModularImage result = new(depth.Bits);
        int channels = image.Channels, first = image.ColorChannels - colors, count = channels - first;
        for (int i = 0; i < count; i++)
        {
            JxlChannel c = new(image.Width, image.Height);
            c.Allocate();
            result.Channels.Add(c);
        }
        bool encodes = EncodesGray(image);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<float> s = image.Row(y)[(first + i)..];
                    Span<int> d = result.Channels[i].Row(y);
                    if (encodes && i < colors) for (int x = 0, k = 0; x < d.Length && k < s.Length; x++, k += channels) d[x] = Whole((float)PixelGamma.Encode(s[k]), depth.Bits);
                    else if (depth.Bits == 8) for (int x = 0, k = 0; x < d.Length && k < s.Length; x++, k += channels) d[x] = Quantum.ToByte(s[k]);
                    else if (depth.Bits == 16) for (int x = 0, k = 0; x < d.Length && k < s.Length; x++, k += channels) d[x] = Quantum.ToUInt16(s[k]);
                    else for (int x = 0, k = 0; x < d.Length && k < s.Length; x++, k += channels) d[x] = Whole(s[k], 32);
                }
            }
        });
        return result;

        static int Whole(float q, int bits) => bits switch
        {
            8 => Quantum.ToByte(q),
            16 => Quantum.ToUInt16(q),
            _ => BitConverter.SingleToInt32Bits((float)(Quantum.Scale * q)),
        };
    }

    /// <summary>
    /// ExportImagePixels() stores the intensity of gray pixels, for which GetPixelIntensity() applies the gamma of sRGB to linear
    /// ones, unless they have one channel only.
    /// </summary>
    internal static bool EncodesGray(Image image) => image.Colorspace == Colorspace.LinearGray && image.HasAlpha;
}
