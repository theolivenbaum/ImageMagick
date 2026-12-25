// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;

namespace MagickSharp.Coders.JpegXl;

/// <summary>PatchDictionary: rectangles of earlier frames that are blended onto this one.</summary>
internal sealed class JxlPatches
{
    private readonly record struct Patch(int Reference, int SourceX, int SourceY, int Width, int Height, int X, int Y);

    private readonly JxlExtraChannel[] _extras;
    private readonly Patch[] _patches;
    private readonly JxlPatchBlending[] _blendings;
    private readonly int[][] _byRow;

    /// <summary>Whether extra channels take part.</summary>
    internal readonly bool UsesExtraChannels;

    internal JxlPatches(ref JxlBitReader br, int width, int height, JxlExtraChannel[] extras, JxlPicture?[] references)
    {
        _extras = extras;
        JxlHistograms code = JxlHistograms.Decode(ref br, 10);
        JxlSymbolReader reader = new(code, ref br);
        uint count = reader.Read(0, ref br);
        long pixels = (long)width * height, maxReferences = 1024 + pixels / 4, maxPatches = maxReferences * 4;
        if (count > maxReferences) throw CoderSupport.Corrupt("patches");
        List<Patch> patches = [];
        List<JxlPatchBlending> blendings = [];
        long area = 0;
        for (uint id = 0; id < count; id++)
        {
            br.Check();
            uint reference = reader.Read(1, ref br);
            if (reference >= references.Length || references[reference] is not { IsXyb: true } picture) throw CoderSupport.Corrupt("patch reference");
            uint x0 = reader.Read(3, ref br), y0 = reader.Read(3, ref br);
            long w = reader.Read(2, ref br) + 1L, h = reader.Read(2, ref br) + 1L;
            if (x0 + w > picture.Width || y0 + h > picture.Height) throw CoderSupport.Corrupt("patch position");
            long uses = reader.Read(7, ref br) + 1L;
            if (patches.Count + uses > maxPatches || (patches.Count + uses) * (extras.Length + 1) > maxPatches * 4) throw CoderSupport.Corrupt("patches");
            // A limit of our own, on time: no encoder covers the picture hundreds of times.
            area += uses * w * h;
            if (area > (pixels + 65536) * 256) throw CoderSupport.Corrupt("patches");
            for (long i = 0; i < uses; i++)
            {
                br.Check();
                long x = reader.Read(i == 0 ? 4 : 6, ref br), y = reader.Read(i == 0 ? 4 : 6, ref br);
                if (i > 0) (x, y) = ((long)patches[^1].X + JxlBitReader.UnpackSigned((uint)x), (long)patches[^1].Y + JxlBitReader.UnpackSigned((uint)y));
                if (x < 0 || y < 0 || x + w > width || y + h > height) throw CoderSupport.Corrupt("patch position");
                for (int j = 0; j <= extras.Length; j++)
                {
                    uint mode = reader.Read(5, ref br);
                    if (mode > (uint)JxlPatchMode.WeightedAddBelow) throw CoderSupport.Corrupt("patch blend mode");
                    bool usesAlpha = mode >= (uint)JxlPatchMode.BlendAbove;
                    UsesExtraChannels |= usesAlpha || mode != 0 && j > 0;
                    uint alpha = usesAlpha && extras.Length > 1 ? reader.Read(8, ref br) : 0;
                    if (alpha > 0 && alpha >= extras.Length) throw CoderSupport.Corrupt("patch alpha channel");
                    bool clamp = (usesAlpha || mode == (uint)JxlPatchMode.Multiply) && reader.Read(9, ref br) != 0;
                    blendings.Add(new((JxlPatchMode)mode, (int)alpha, clamp));
                }
                patches.Add(new((int)reference, (int)x0, (int)y0, (int)w, (int)h, (int)x, (int)y));
            }
        }
        reader.Finish();
        (_patches, _blendings) = ([.. patches], [.. blendings]);

        // The patches that touch each stripe of rows, in the order of the stream.
        List<int>?[] rows = new List<int>?[(height + Stripe - 1) / Stripe];
        for (int i = 0; i < _patches.Length; i++)
            for (int s = _patches[i].Y / Stripe; s <= (_patches[i].Y + _patches[i].Height - 1) / Stripe; s++) (rows[s] ??= []).Add(i);
        _byRow = Array.ConvertAll(rows, static r => r?.ToArray() ?? []);
    }

    private const int Stripe = 16;

    internal bool Touches(int y) => _byRow[y / Stripe].Length > 0;

    /// <summary>Blends the patches of row y onto it. The channels of the row lie <paramref name="stride"/> samples apart.</summary>
    internal void AddRow(JxlPicture?[] references, Span<float> row, int stride, int width, int y)
    {
        JxlBlender? blender = null;
        float[] rented = [];
        foreach (int i in _byRow[y / Stripe])
        {
            ref readonly Patch p = ref _patches[i];
            int n = Math.Min(p.Width, width - p.X);
            if (y < p.Y || y >= p.Y + p.Height || n <= 0) continue;
            blender ??= new(_extras);
            int channels = 3 + _extras.Length;
            if (rented.Length < channels * n)
            {
                if (rented.Length > 0) ArrayPool<float>.Shared.Return(rented);
                rented = ArrayPool<float>.Shared.Rent(channels * n);
            }
            JxlPicture source = references[p.Reference]!;
            // Both sides need the same distance between channels.
            float[] below = ArrayPool<float>.Shared.Rent(channels * n);
            for (int c = 0; c < channels; c++)
            {
                source.Planes[c].Row(p.SourceY + y - p.Y).Slice(p.SourceX, n).CopyTo(rented.AsSpan(c * n));
                row.Slice(c * stride + p.X, n).CopyTo(below.AsSpan(c * n));
            }
            blender.Blend(below, rented, below, n, n, _blendings.AsSpan(i * (_extras.Length + 1), _extras.Length + 1));
            for (int c = 0; c < channels; c++) below.AsSpan(c * n, n).CopyTo(row[(c * stride + p.X)..]);
            ArrayPool<float>.Shared.Return(below);
        }
        if (rented.Length > 0) ArrayPool<float>.Shared.Return(rented);
    }
}
