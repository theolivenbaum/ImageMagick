// Ported from OpenJPEG 2.5.0 (j2k.c, jp2.c, dwt.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>What coders/jp2.c sets in opj_cparameters_t.</summary>
internal sealed class EncoderSettings
{
    public int Resolutions, Layers = 1;
    public float[] Rates = new float[100], Distortions = new float[100];
    public bool AllocateRates = true, FixedQuality, Tiled, ComponentTransform;
    public int TileWidth, TileHeight, TileX, TileY;
    public J2kProgression Progression;
    public byte[]? Comment;
    /// <summary>CinemaProfileCompliance() applies: 0 none, 2 for 2K, 4 for 4K, 1 for the common part only.</summary>
    public int Cinema;
}

/// <summary>Writes a codestream, and the boxes of a JP2 file around it.</summary>
internal static class J2kWriter
{
    private const int CinemaCodestream = 1302083, CinemaComponent = 1041666;

    private static MagickException Error(string message) => new("UnableToEncodeImageFile: " + message);

    public static void Write(CodestreamBuffer output, J2kImage image, ISampleSource source, EncoderSettings s, bool boxes)
    {
        EncoderParams p = Setup(image, s, out bool cinema);
        int codestream = 0;
        if (boxes)
        {
            WriteBoxes(output, image);
            codestream = output.Length;
            output.Write32(0);
            output.Write("jp2c"u8);
        }
        int tiles = (int)(p.Grid.Tw * p.Grid.Th), runs = Math.Max(p.ResolutionRuns.Length, 1);
        int parts = p.PartPerComponent ? runs * image.Components.Length : 1;
        int lengths = WriteMainHeader(output, p, s, cinema, tiles * parts);
        float[] rates = TileRates(p, output.Length, parts, out int[] tileOf);
        long room = TileRoom(p, tiles * parts);
        for (int t = 0; t < tiles; t++)
        {
            using TileEncoder tile = new(p, t);
            // The original assembles a tile in a buffer of this size and fails when it is too small.
            long left = room;
            for (int part = 0; part < parts; part++)
            {
                int start = output.Length;
                output.Write16(J2k.Sot);
                output.Write16(10);
                output.Write16(t);
                output.Write32(0);
                output.Write8(part);
                output.Write8(parts);
                if (part == 0 && !p.Cinema && p.ResolutionRuns.Length > 0) WriteProgressionChanges(output, p);
                long limit = Math.Min(left - (output.Length - start) - 4, int.MaxValue);
                if (limit < 0) throw Error("not enough room for a tile part");
                if (part == 0) tile.Encode(source, rates.AsSpan(tileOf[t], p.Layers), (int)limit);
                output.Write16(J2k.Sod);
                tile.WritePackets(output, (int)limit, part / image.Components.Length, part % image.Components.Length);
                int length = output.Length - start;
                output.Patch32(start + 6, (uint)length);
                left -= length;
                if (lengths > 0)
                {
                    if (tiles * parts > 255) output.Patch8(lengths++, t >> 8);
                    output.Patch8(lengths++, t);
                    output.Patch32(lengths, (uint)length);
                    lengths += 4;
                }
            }
        }
        output.Write16(J2k.Eoc);
        if (boxes) output.Patch32(codestream, (uint)(output.Length - codestream));
    }

    /// <summary>opj_j2k_setup_encoder().</summary>
    private static EncoderParams Setup(J2kImage image, EncoderSettings s, out bool cinema)
    {
        J2kComponent first = image.Components[0];
        int components = image.Components.Length, resolutions = s.Resolutions;
        if (s.Cinema == 2 && resolutions > 6) resolutions = 6;
        if (s.Cinema == 4) resolutions = Math.Clamp(resolutions, 1, 7);
        if (resolutions is < 1 or > J2k.MaxResolutions) throw Error("invalid number of resolutions");
        cinema = s.Cinema != 0;
        if (s.Cinema == 1) throw Error("invalid image size for digital cinema");
        // Files of the profile need three components and a limited size; others only get its parameters.
        bool compliant = cinema && components == 3 && first.Precision == 12
            && (s.Cinema == 2 ? first.W <= 2048 && first.H <= 1080 : first.W <= 4096 && first.H <= 2160);

        EncoderParams p = new()
        {
            Image = image, Components = new J2kTileComponentParams[components], Rates = s.Rates, Distortions = s.Distortions,
            Progression = s.Progression, Layers = s.Layers, AllocateRates = s.AllocateRates, FixedQuality = s.FixedQuality,
            ComponentTransform = s.ComponentTransform ? 1 : 0, Cinema = compliant, Cinema4K = compliant && s.Cinema == 4,
            PartPerComponent = cinema,
        };
        if (cinema)
        {
            p.Rates = [(float)unchecked((uint)components * first.W * first.H * (uint)first.Precision) / (float)unchecked((uint)CinemaCodestream * 8 * first.Dx * first.Dy)];
            (p.Layers, p.AllocateRates, p.MaxComponentSize, p.Progression) = (1, true, CinemaComponent, J2kProgression.Cprl);
            if (s.Cinema == 4) p.ResolutionRuns = [(0, resolutions - 1), (resolutions - 1, resolutions)];
        }
        // Rates count only for the profile or without a quality.
        float[] rates = new float[p.Layers], distortions = new float[p.Layers];
        for (int i = 0; i < p.Layers; i++)
        {
            if (s.FixedQuality) distortions[i] = s.Distortions[i];
            if (compliant || !s.FixedQuality) rates[i] = p.Rates[i];
            if (!s.FixedQuality && rates[i] <= 1) rates[i] = 0;
        }
        (p.Rates, p.Distortions) = (rates, distortions);

        ref J2kTileGrid grid = ref p.Grid;
        if (s.Tiled && !cinema)
        {
            if (s.TileWidth <= 0 || s.TileHeight <= 0 || s.TileX < 0 || s.TileY < 0) throw Error("invalid tile size");
            long tw = J2k.CeilDiv((int)image.X1 - s.TileX, s.TileWidth), th = J2k.CeilDiv((int)image.Y1 - s.TileY, s.TileHeight);
            if (tw <= 0 || th <= 0 || tw > 65535 / th) throw Error("invalid number of tiles");
            grid = new J2kTileGrid
            {
                Tx0 = (uint)s.TileX, Ty0 = (uint)s.TileY, Tdx = (uint)s.TileWidth, Tdy = (uint)s.TileHeight, Tw = (uint)tw, Th = (uint)th,
            };
        }
        else grid = new J2kTileGrid { Tdx = image.X1, Tdy = image.Y1, Tw = 1, Th = 1 };
        if (resolutions > 32 || grid.Tdx < 1u << resolutions - 1 || grid.Tdy < 1u << resolutions - 1)
            throw Error("number of resolutions is too high in comparison to the size of tiles");

        for (int c = 0; c < components; c++)
        {
            int precision = image.Components[c].Precision;
            var precincts = new byte[resolutions];
            for (int r = 0; r < resolutions; r++) precincts[r] = (byte)(!cinema ? 0xFF : r == 0 ? 0x77 : 0x88);
            p.Components[c] = new J2kTileComponentParams
            {
                CodingStyle = cinema ? J2k.StylePrecincts : 0, Resolutions = resolutions,
                BlockWidthExp = cinema ? 5 : 6, BlockHeightExp = cinema ? 5 : 6, Reversible = cinema ? 0 : 1,
                QuantStyle = cinema ? J2k.ScalarExpounded : J2k.NoQuantization, GuardBits = 2,
                DcLevelShift = 1 << precision - 1, Precincts = precincts, Steps = Steps(resolutions, precision, !cinema),
            };
        }
        return p;
    }

    /// <summary>opj_dwt_calc_explicit_stepsizes().</summary>
    private static J2kStep[] Steps(int resolutions, int precision, bool reversible)
    {
        var steps = new J2kStep[3 * resolutions - 2];
        for (int band = 0; band < steps.Length; band++)
        {
            int resolution = band == 0 ? 0 : (band - 1) / 3 + 1, orientation = band == 0 ? 0 : (band - 1) % 3 + 1;
            int gain = !reversible ? 0 : orientation switch { 0 => 0, 3 => 2, _ => 1 };
            double step = reversible ? 1 : 1 / TileEncoder.Norm(false, resolutions - 1 - resolution, orientation);
            int size = (int)Math.Floor(step * 8192.0), log = BitOperations.Log2((uint)size), n = 11 - log;
            steps[band] = new J2kStep((short)(precision + gain - (log - 13)), (short)((n < 0 ? size >> -n : size << n) & 0x7FF));
        }
        return steps;
    }

    /// <summary>Returns the position of the first entry of the TLM marker, or 0 without one.</summary>
    private static int WriteMainHeader(CodestreamBuffer output, EncoderParams p, EncoderSettings s, bool cinema, int totalParts)
    {
        J2kImage image = p.Image;
        ref readonly J2kTileComponentParams t = ref p.Components[0];
        output.Write16(J2k.Soc);
        output.Write16(J2k.Siz);
        output.Write16(38 + 3 * image.Components.Length);
        output.Write16(p.Cinema4K ? 4 : p.Cinema ? 3 : 0);
        ReadOnlySpan<uint> sizes = [image.X1, image.Y1, image.X0, image.Y0, p.Grid.Tdx, p.Grid.Tdy, p.Grid.Tx0, p.Grid.Ty0];
        foreach (uint v in sizes) output.Write32(v);
        output.Write16(image.Components.Length);
        foreach (J2kComponent c in image.Components)
        {
            output.Write8(c.Precision - 1);
            output.Write8((int)c.Dx);
            output.Write8((int)c.Dy);
        }

        output.Write16(J2k.Cod);
        output.Write16(12 + (cinema ? t.Resolutions : 0));
        output.Write8(t.CodingStyle);
        output.Write8((int)p.Progression);
        output.Write16(p.Layers);
        output.Write8(p.ComponentTransform);
        output.Write8(t.Resolutions - 1);
        output.Write8(t.BlockWidthExp - 2);
        output.Write8(t.BlockHeightExp - 2);
        output.Write8(0);
        output.Write8(t.Reversible);
        if (cinema) output.Write(t.Precincts);

        output.Write16(J2k.Qcd);
        output.Write16(3 + t.Steps.Length * (cinema ? 2 : 1));
        output.Write8(t.QuantStyle | t.GuardBits << 5);
        foreach (J2kStep step in t.Steps)
        {
            if (cinema) output.Write16((step.Exponent << 11) + step.Mantissa);
            else output.Write8(step.Exponent << 3);
        }

        int lengths = 0;
        if (cinema)
        {
            int entries = totalParts * (totalParts > 255 ? 6 : 5);
            output.Write16(J2k.Tlm);
            output.Write16(4 + entries);
            output.Write8(0);
            output.Write8(totalParts > 255 ? 0x60 : 0x50);
            lengths = output.Length;
            output.Free(entries)[..entries].Clear();
            output.Advance(entries);
            if (p.Cinema4K) WriteProgressionChanges(output, p);
        }
        ReadOnlySpan<byte> comment = s.Comment ?? "Created by OpenJPEG version 2.5.0"u8;
        output.Write16(J2k.Com);
        output.Write16(comment.Length + 4);
        output.Write16(1);
        output.Write(comment);
        return lengths;
    }

    private static void WriteProgressionChanges(CodestreamBuffer output, EncoderParams p)
    {
        output.Write16(J2k.Poc);
        output.Write16(2 + 7 * p.ResolutionRuns.Length);
        foreach ((int first, int end) in p.ResolutionRuns)
        {
            output.Write8(first);
            output.Write8(0);
            output.Write16(1);
            output.Write8(end);
            output.Write8(Math.Min(3, p.Components.Length));
            output.Write8((int)J2kProgression.Cprl);
        }
    }

    /// <summary>
    /// First part of opj_j2k_update_rates(): compression ratios to bytes for each layer of each tile. <paramref name="tileOf"/>
    /// holds where the layers of a tile start.
    /// </summary>
    private static float[] TileRates(EncoderParams p, int written, int parts, out int[] tileOf)
    {
        J2kTileGrid g = p.Grid;
        J2kComponent first = p.Image.Components[0];
        uint tiles = g.Tw * g.Th;
        tileOf = new int[tiles];
        if (!p.Rates.AsSpan().ContainsAnyExcept(0f)) return new float[p.Layers];
        var all = new float[checked(tiles * p.Layers)];
        uint empty = 8 * first.Dx * first.Dy, pixel = (uint)(p.Image.Components.Length * first.Precision);
        float remove = written / (float)tiles, offset = p.PartPerComponent ? (float)((parts - 1) * 14) / p.Layers : 0;
        for (int t = 0; t < tiles; t++)
        {
            tileOf[t] = t * p.Layers;
            Span<float> rates = all.AsSpan(t * p.Layers, p.Layers);
            uint tx = g.Tx0 + (uint)t % g.Tw * g.Tdx, ty = g.Ty0 + (uint)t / g.Tw * g.Tdy;
            uint w = Math.Min(tx + g.Tdx, p.Image.X1) - Math.Max(tx, p.Image.X0), h = Math.Min(ty + g.Tdy, p.Image.Y1) - Math.Max(ty, p.Image.Y0);
            for (int k = 0; k < rates.Length; k++)
            {
                float rate = p.Rates[k];
                rates[k] = rate > 0 ? (float)((double)pixel * w * h / (double)(rate * (float)empty)) - offset : rate;
            }
            if (rates[0] > 0)
            {
                rates[0] -= remove;
                if (rates[0] < 30) rates[0] = 30;
            }
            for (int k = 1; k < rates.Length; k++)
            {
                if (!(rates[k] > 0)) continue;
                rates[k] -= k == rates.Length - 1 ? remove + 2 : remove;
                if (rates[k] < rates[k - 1] + 10) rates[k] = rates[k - 1] + 20;
            }
        }
        return all;
    }

    /// <summary>Second part of opj_j2k_update_rates(): the size of the buffer for the tile parts of a tile.</summary>
    private static long TileRoom(EncoderParams p, int totalParts)
    {
        ulong bits = 0;
        foreach (J2kComponent c in p.Image.Components) bits += (ulong)J2k.CeilDiv(p.Grid.Tdx, c.Dx) * J2k.CeilDiv(p.Grid.Tdy, c.Dy) * (uint)c.Precision;
        long room = (long)(bits * 1.4 / 8) + 500 + 12L * (totalParts / (int)(p.Grid.Tw * p.Grid.Th));
        if (!p.Cinema)
            room += (p.Components.Length - 1) * 2 * (6 + 5 + (p.Components[0].CodingStyle != 0 ? p.Components[0].Resolutions : 0));
        return Math.Min(room + 4 + 9 * Math.Max(p.ResolutionRuns.Length, 1), uint.MaxValue);
    }

    /// <summary>opj_jp2_setup_encoder() and the boxes before the codestream.</summary>
    private static void WriteBoxes(CodestreamBuffer output, J2kImage image)
    {
        output.Write([0, 0, 0, 12, (byte)'j', (byte)'P', (byte)' ', (byte)' ', 0x0D, 0x0A, 0x87, 0x0A]);
        output.Write([0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'j', (byte)'p', (byte)'2', (byte)' ', 0, 0, 0, 0, (byte)'j', (byte)'p', (byte)'2', (byte)' ']);
        J2kComponent[] all = image.Components;
        int alpha = Array.FindIndex(all, c => c.Alpha != 0), colors = image.ColorSpace == J2kColorSpace.Gray ? 1 : 3;
        if (alpha < colors) alpha = -1;
        output.Write32((uint)(8 + 22 + 15 + (alpha >= 0 ? 10 + 6 * all.Length : 0)));
        output.Write("jp2h"u8);
        output.Write32(22);
        output.Write("ihdr"u8);
        output.Write32(image.Y1 - image.Y0);
        output.Write32(image.X1 - image.X0);
        output.Write16(all.Length);
        output.Write([(byte)(all[0].Precision - 1), 7, 0, 0]);
        output.Write32(15);
        output.Write("colr"u8);
        output.Write([1, 0, 0]);
        output.Write32(image.ColorSpace switch { J2kColorSpace.Srgb => 16, J2kColorSpace.Gray => 17, _ => 18 });
        if (alpha < 0) return;
        output.Write32((uint)(10 + 6 * all.Length));
        output.Write("cdef"u8);
        output.Write16(all.Length);
        for (int c = 0; c < all.Length; c++)
        {
            output.Write16(c);
            output.Write16(c < colors ? 0 : c == alpha ? 1 : 65535);
            output.Write16(c < colors ? c + 1 : c == alpha ? 0 : 65535);
        }
    }
}
