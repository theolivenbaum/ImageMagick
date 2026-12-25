// Ported from OpenJPEG 2.5.0 (openjpeg.h, j2k.h, opj_intmath.h), BSD-2-Clause: licenses/openjpeg.txt.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>One component of the image (opj_image_comp_t). Coordinates are on the component's own grid.</summary>
internal sealed class J2kComponent
{
    public uint Dx = 1, Dy = 1, W, H, X0, Y0;
    public int Precision;
    public bool Signed;
    /// <summary>Number of resolutions left out while decoding (cp_reduce).</summary>
    public uint Factor;
    public int ResolutionDecoded;
    /// <summary>Samples, W per row. Rented when <see cref="Pooled"/>.</summary>
    public int[]? Data;
    public bool Pooled;
    /// <summary>Channel type of the cdef box: 0 colour, 1 opacity, 2 premultiplied opacity.</summary>
    public int Alpha;

    public J2kComponent Clone() => (J2kComponent)MemberwiseClone();

    public void Release()
    {
        if (Pooled && Data is not null) ArrayPool<int>.Shared.Return(Data);
        (Data, Pooled) = (null, false);
    }
}

internal enum J2kColorSpace { Unknown = -1, Unspecified = 0, Srgb = 1, Gray = 2, Sycc = 3, Eycc = 4, Cmyk = 5 }

/// <summary>opj_image_t. The corners are on the reference grid.</summary>
internal sealed class J2kImage
{
    public uint X0, Y0, X1, Y1;
    public J2kComponent[] Components = [];
    public J2kColorSpace ColorSpace;
    public byte[]? IccProfile;

    public void Release()
    {
        foreach (J2kComponent c in Components) c.Release();
    }
}

internal enum J2kProgression { Lrcp, Rlcp, Rpcl, Pcrl, Cprl, Unknown = -1 }

/// <summary>Quantiser step of one sub-band: exponent and 11-bit mantissa.</summary>
internal readonly record struct J2kStep(short Exponent, short Mantissa);

/// <summary>
/// Coding parameters of one tile component (opj_tccp_t). The arrays are never changed in place, because tiles and
/// components share them.
/// </summary>
internal struct J2kTileComponentParams
{
    public int CodingStyle, Resolutions, BlockWidthExp, BlockHeightExp, BlockStyle;
    /// <summary>1: reversible 5/3 transform; 0: irreversible 9/7.</summary>
    public int Reversible;
    public int QuantStyle, GuardBits, RoiShift, DcLevelShift;
    public J2kStep[] Steps;
    /// <summary>Precinct size exponents: width in the low four bits, height in the high four.</summary>
    public byte[] Precincts;

    public readonly int PrecinctWidth(int resolution) => Precincts[resolution] & 15;
    public readonly int PrecinctHeight(int resolution) => Precincts[resolution] >> 4;
}

/// <summary>A progression order change (opj_poc_t).</summary>
internal struct J2kPoc
{
    public uint Resolution0, Component0, Layer1, Resolution1, Component1;
    public J2kProgression Progression;
    // Encoder only: the limits and the running state of each tile part.
    public int Tile;
    public uint Layer0, Precinct0, Precinct1;
}

/// <summary>Geometry of the tile grid (part of opj_cp_t).</summary>
internal struct J2kTileGrid
{
    public uint Tx0, Ty0, Tdx, Tdy, Tw, Th;
}

/// <summary>Style bits and limits of the codestream syntax.</summary>
internal static class J2k
{
    public const int StylePrecincts = 1, StyleSop = 2, StyleEph = 4;
    public const int BlockLazy = 1, BlockReset = 2, BlockTermAll = 4, BlockVsc = 8, BlockPterm = 16, BlockSegSym = 32,
        BlockHt = 64, BlockHtMixed = 128;
    public const int NoQuantization = 0, ScalarDerived = 1, ScalarExpounded = 2;
    public const int MaxResolutions = 33, MaxBands = 3 * MaxResolutions - 2, MaxPocs = 32;

    public const int Soc = 0xFF4F, Sot = 0xFF90, Sod = 0xFF93, Eoc = 0xFFD9, Cap = 0xFF50, Siz = 0xFF51, Cod = 0xFF52,
        Coc = 0xFF53, Cpf = 0xFF59, Rgn = 0xFF5E, Qcd = 0xFF5C, Qcc = 0xFF5D, Poc = 0xFF5F, Tlm = 0xFF55, Plm = 0xFF57,
        Plt = 0xFF58, Ppm = 0xFF60, Ppt = 0xFF61, Sop = 0xFF91, Eph = 0xFF92, Crg = 0xFF63, Com = 0xFF64, Cbd = 0xFF78,
        Mcc = 0xFF75, Mct = 0xFF74, Mco = 0xFF77;

    public static MagickException Error(string message) => new("UnableToDecodeImageFile: " + message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint CeilDiv(uint a, uint b) => (uint)(((ulong)a + b - 1) / b);

    /// <summary>opj_int_ceildiv().</summary>
    public static int CeilDiv(int a, int b) => (int)(((long)a + b - 1) / b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint CeilDivPow2(uint a, int b) => b >= 32 ? (a != 0 ? 1u : 0u) : (uint)((a + (1ul << b) - 1) >> b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CeilDivPow2(long a, int b) => (int)((a + (1L << b) - 1) >> b);

    public static uint AddSaturate(uint a, uint b) => (uint)Math.Min((ulong)a + b, uint.MaxValue);

    public static uint SubtractSaturate(uint a, uint b) => a >= b ? a - b : 0;

    /// <summary>The part of a tile that the image covers.</summary>
    public static void TileBounds(in J2kTileGrid g, J2kImage image, int tile, out uint x0, out uint y0, out uint x1, out uint y1)
    {
        uint p = (uint)tile % g.Tw, q = (uint)tile / g.Tw, tx = g.Tx0 + p * g.Tdx, ty = g.Ty0 + q * g.Tdy;
        x0 = Math.Max(tx, image.X0);
        x1 = Math.Min(AddSaturate(tx, g.Tdx), image.X1);
        y0 = Math.Max(ty, image.Y0);
        y1 = Math.Min(AddSaturate(ty, g.Tdy), image.Y1);
    }
}
