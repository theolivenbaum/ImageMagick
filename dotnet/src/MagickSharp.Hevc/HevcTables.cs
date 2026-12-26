namespace MagickSharp.Coders.Hevc;

/// <summary>Constant tables of ITU-T H.265.</summary>
internal static class HevcTables
{
    // Where the contexts of each syntax element start in the table of context variables.
    public const int SaoMerge = 0, SaoType = 1, SplitCu = 2, TransquantBypass = 5, PartMode = 6, PrevIntraPred = 7,
        ChromaPredMode = 8, SplitTransform = 9, CbfLuma = 12, CbfChroma = 14, QpDelta = 19, TransformSkip = 21, LastX = 23,
        LastY = 41, CodedSubBlock = 59, SigCoeff = 63, Greater1 = 107, Greater2 = 131, ChromaQpOffsetFlag = 137,
        ChromaQpOffsetIndex = 138, ResScaleAbs = 139, ResScaleSign = 147, ContextCount = 149;

    /// <summary>initValue of tables 9-5 to 9-37 for initType 0 (I slices), in the order of the constants above.</summary>
    public static ReadOnlySpan<byte> InitValues =>
    [
        153, 200, 139, 141, 157, 154, 184, 184, 63, 153, 138, 138, 111, 141, 94, 138, 182, 154, 154, 154, 154, 139, 139,
        110, 110, 124, 125, 140, 153, 125, 127, 140, 109, 111, 143, 127, 111, 79, 108, 123, 63,
        110, 110, 124, 125, 140, 153, 125, 127, 140, 109, 111, 143, 127, 111, 79, 108, 123, 63,
        91, 171, 134, 141,
        111, 111, 125, 110, 110, 94, 124, 108, 124, 107, 125, 141, 179, 153, 125, 107,
        125, 141, 179, 153, 125, 107, 125, 141, 179, 153, 125, 140, 139, 182, 182, 152,
        136, 152, 136, 153, 136, 139, 111, 136, 139, 111, 141, 111,
        140, 92, 137, 138, 140, 152, 138, 139, 153, 74, 149, 92, 139, 107, 122, 152,
        140, 179, 166, 182, 140, 227, 122, 197,
        138, 153, 136, 167, 152, 152,
        154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154, 154,
    ];

    /// <summary>rangeTabLps, table 9-52: four entries for each pStateIdx.</summary>
    public static ReadOnlySpan<byte> RangeLps =>
    [
        128, 176, 208, 240, 128, 167, 197, 227, 128, 158, 187, 216, 123, 150, 178, 205,
        116, 142, 169, 195, 111, 135, 160, 185, 105, 128, 152, 175, 100, 122, 144, 166,
        95, 116, 137, 158, 90, 110, 130, 150, 85, 104, 123, 142, 81, 99, 117, 135,
        77, 94, 111, 128, 73, 89, 105, 122, 69, 85, 100, 116, 66, 80, 95, 110,
        62, 76, 90, 104, 59, 72, 86, 99, 56, 69, 81, 94, 53, 65, 77, 89,
        51, 62, 73, 85, 48, 59, 69, 80, 46, 56, 66, 76, 43, 53, 63, 72,
        41, 50, 59, 69, 39, 48, 56, 65, 37, 45, 54, 62, 35, 43, 51, 59,
        33, 41, 48, 56, 32, 39, 46, 53, 30, 37, 43, 50, 29, 35, 41, 48,
        27, 33, 39, 45, 26, 31, 37, 43, 24, 30, 35, 41, 23, 28, 33, 39,
        22, 27, 32, 37, 21, 26, 30, 35, 20, 24, 29, 33, 19, 23, 27, 31,
        18, 22, 26, 30, 17, 21, 25, 28, 16, 20, 23, 27, 15, 19, 22, 25,
        14, 18, 21, 24, 14, 17, 20, 23, 13, 16, 19, 22, 12, 15, 18, 21,
        12, 14, 17, 20, 11, 14, 16, 19, 11, 13, 15, 18, 10, 12, 15, 17,
        10, 12, 14, 16, 9, 11, 13, 15, 9, 11, 12, 14, 8, 10, 12, 14,
        8, 9, 11, 13, 7, 9, 11, 12, 7, 9, 10, 12, 7, 8, 10, 11,
        6, 8, 9, 11, 6, 7, 9, 10, 6, 7, 8, 9, 2, 2, 2, 2,
    ];

    private static ReadOnlySpan<byte> NextLps =>
    [
        0, 0, 1, 2, 2, 4, 4, 5, 6, 7, 8, 9, 9, 11, 11, 12, 13, 13, 15, 15, 16, 16, 18, 18, 19, 19, 21, 21, 22, 22, 23, 24,
        24, 25, 26, 26, 27, 27, 28, 29, 29, 30, 30, 30, 31, 32, 32, 33, 33, 33, 34, 34, 35, 35, 35, 36, 36, 36, 37, 37, 37, 38, 38, 63,
    ];

    /// <summary>
    /// Next state of a context, indexed by state (pStateIdx * 2 + valMps) and, 128 further on, whether the least probable
    /// symbol came.
    /// </summary>
    public static readonly byte[] NextState = MakeNextState();

    private static byte[] MakeNextState()
    {
        byte[] table = new byte[256];
        for (int s = 0; s < 128; s++)
        {
            int state = s >> 1, mps = s & 1;
            table[s] = (byte)((state < 62 ? state + 1 : state) << 1 | mps);
            table[128 + s] = (byte)(NextLps[state] << 1 | (state == 0 ? 1 - mps : mps));
        }
        return table;
    }

    /// <summary>Coefficients of the 32-point transform, one row per frequency (8-319 with the symmetry left out).</summary>
    public static ReadOnlySpan<sbyte> Transform32 =>
    [
        64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64, 64,
        90, 90, 88, 85, 82, 78, 73, 67, 61, 54, 46, 38, 31, 22, 13, 4,
        90, 87, 80, 70, 57, 43, 25, 9, -9, -25, -43, -57, -70, -80, -87, -90,
        90, 82, 67, 46, 22, -4, -31, -54, -73, -85, -90, -88, -78, -61, -38, -13,
        89, 75, 50, 18, -18, -50, -75, -89, -89, -75, -50, -18, 18, 50, 75, 89,
        88, 67, 31, -13, -54, -82, -90, -78, -46, -4, 38, 73, 90, 85, 61, 22,
        87, 57, 9, -43, -80, -90, -70, -25, 25, 70, 90, 80, 43, -9, -57, -87,
        85, 46, -13, -67, -90, -73, -22, 38, 82, 88, 54, -4, -61, -90, -78, -31,
        83, 36, -36, -83, -83, -36, 36, 83, 83, 36, -36, -83, -83, -36, 36, 83,
        82, 22, -54, -90, -61, 13, 78, 85, 31, -46, -90, -67, 4, 73, 88, 38,
        80, 9, -70, -87, -25, 57, 90, 43, -43, -90, -57, 25, 87, 70, -9, -80,
        78, -4, -82, -73, 13, 85, 67, -22, -88, -61, 31, 90, 54, -38, -90, -46,
        75, -18, -89, -50, 50, 89, 18, -75, -75, 18, 89, 50, -50, -89, -18, 75,
        73, -31, -90, -22, 78, 67, -38, -90, -13, 82, 61, -46, -88, -4, 85, 54,
        70, -43, -87, 9, 90, 25, -80, -57, 57, 80, -25, -90, -9, 87, 43, -70,
        67, -54, -78, 38, 85, -22, -90, 4, 90, 13, -88, -31, 82, 46, -73, -61,
        64, -64, -64, 64, 64, -64, -64, 64, 64, -64, -64, 64, 64, -64, -64, 64,
        61, -73, -46, 82, 31, -88, -13, 90, -4, -90, 22, 85, -38, -78, 54, 67,
        57, -80, -25, 90, -9, -87, 43, 70, -70, -43, 87, 9, -90, 25, 80, -57,
        54, -85, -4, 88, -46, -61, 82, 13, -90, 38, 67, -78, -22, 90, -31, -73,
        50, -89, 18, 75, -75, -18, 89, -50, -50, 89, -18, -75, 75, 18, -89, 50,
        46, -90, 38, 54, -90, 31, 61, -88, 22, 67, -85, 13, 73, -82, 4, 78,
        43, -90, 57, 25, -87, 70, 9, -80, 80, -9, -70, 87, -25, -57, 90, -43,
        38, -88, 73, -4, -67, 90, -46, -31, 85, -78, 13, 61, -90, 54, 22, -82,
        36, -83, 83, -36, -36, 83, -83, 36, 36, -83, 83, -36, -36, 83, -83, 36,
        31, -78, 90, -61, 4, 54, -88, 82, -38, -22, 73, -90, 67, -13, -46, 85,
        25, -70, 90, -80, 43, 9, -57, 87, -87, 57, -9, -43, 80, -90, 70, -25,
        22, -61, 85, -90, 73, -38, -4, 46, -78, 90, -82, 54, -13, -31, 67, -88,
        18, -50, 75, -89, 89, -75, 50, -18, -18, 50, -75, 89, -89, 75, -50, 18,
        13, -38, 61, -78, 88, -90, 85, -73, 54, -31, 4, 22, -46, 67, -82, 90,
        9, -25, 43, -57, 70, -80, 87, -90, 90, -87, 80, -70, 57, -43, 25, -9,
        4, -13, 22, -31, 38, -46, 54, -61, 67, -73, 78, -82, 85, -88, 90, -90,
    ];

    /// <summary>levelScale (8.6.3).</summary>
    public static ReadOnlySpan<byte> LevelScale => [40, 45, 51, 57, 64, 72];

    /// <summary>intraPredAngle by mode, table 8-5.</summary>
    public static ReadOnlySpan<sbyte> IntraAngle =>
    [
        0, 0, 32, 26, 21, 17, 13, 9, 5, 2, 0, -2, -5, -9, -13, -17, -21, -26,
        -32, -26, -21, -17, -13, -9, -5, -2, 0, 2, 5, 9, 13, 17, 21, 26, 32,
    ];

    /// <summary>invAngle for modes 11 to 25, negated: table 8-6.</summary>
    public static ReadOnlySpan<short> InverseAngle => [4096, 1638, 910, 630, 482, 390, 315, 256, 315, 390, 482, 630, 910, 1638, 4096];

    /// <summary>Mode of 4:2:2 chroma, table 8-3.</summary>
    public static ReadOnlySpan<byte> Chroma422Mode =>
    [
        0, 1, 2, 2, 2, 2, 3, 5, 7, 8, 10, 12, 13, 15, 17, 18, 19, 20,
        21, 22, 23, 23, 24, 24, 25, 25, 26, 27, 27, 28, 28, 29, 29, 30, 31,
    ];

    private static ReadOnlySpan<byte> ChromaQp420 => [29, 30, 31, 32, 33, 33, 34, 34, 35, 35, 36, 36, 37, 37];

    /// <summary>QpC, table 8-10; <paramref name="qp"/> is at most 57.</summary>
    public static int ChromaQp(int qp, bool is420)
        => !is420 ? Math.Min(qp, 51) : qp < 30 ? qp : qp > 43 ? qp - 6 : ChromaQp420[qp - 30];

    /// <summary>beta', table 8-12.</summary>
    public static ReadOnlySpan<byte> Beta =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 22, 24,
        26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56, 58, 60, 62, 64,
    ];

    /// <summary>tC', table 8-12.</summary>
    public static ReadOnlySpan<byte> Tc =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 3,
        3, 3, 3, 4, 4, 4, 5, 5, 6, 6, 7, 8, 9, 10, 11, 13, 14, 16, 18, 20, 22, 24,
    ];

    /// <summary>Default scaling lists of intra blocks from 8x8 up, table 7-6, then of inter blocks.</summary>
    public static ReadOnlySpan<byte> DefaultScaling =>
    [
        16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 17, 16, 17, 16, 17, 18, 17, 18, 18, 17, 18, 21, 19, 20, 21, 20, 19, 21, 24, 22, 22, 24,
        24, 22, 22, 24, 25, 25, 27, 30, 27, 25, 25, 29, 31, 35, 35, 31, 29, 36, 41, 44, 41, 36, 47, 54, 54, 47, 65, 70, 65, 88, 88, 115,
        16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 17, 17, 17, 17, 17, 18, 18, 18, 18, 18, 18, 20, 20, 20, 20, 20, 20, 20, 24, 24, 24, 24,
        24, 24, 24, 24, 25, 25, 25, 25, 25, 25, 25, 28, 28, 28, 28, 28, 28, 33, 33, 33, 33, 33, 41, 41, 41, 41, 54, 54, 54, 71, 71, 91,
    ];

    /// <summary>
    /// Scan orders (6.5.3 to 6.5.5) as y * size + x: diagonal, horizontal, vertical for each block size. The horizontal
    /// and the vertical scan do not occur in blocks of more than 8x8.
    /// </summary>
    private static readonly byte[][] Scans = MakeScans();

    /// <param name="log2">log2 of the size of the square, 0 to 3.</param>
    /// <param name="scan">0 diagonal, 1 horizontal, 2 vertical.</param>
    public static ReadOnlySpan<byte> Scan(int log2, int scan) => Scans[log2 * 3 + scan];

    private static byte[][] MakeScans()
    {
        byte[][] scans = new byte[12][];
        for (int log2 = 0; log2 < 4; log2++)
        {
            int size = 1 << log2, i = 0;
            byte[] diagonal = new byte[size * size], horizontal = new byte[size * size], vertical = new byte[size * size];
            for (int d = 0; d < 2 * size - 1; d++)
                for (int x = Math.Max(0, d - size + 1); x <= Math.Min(d, size - 1); x++) diagonal[i++] = (byte)((d - x) * size + x);
            for (i = 0; i < size * size; i++)
            {
                horizontal[i] = (byte)i;
                vertical[i] = (byte)((i & size - 1) * size + (i >> log2));
            }
            (scans[log2 * 3], scans[log2 * 3 + 1], scans[log2 * 3 + 2]) = (diagonal, horizontal, vertical);
        }
        return scans;
    }

    /// <summary>
    /// sigCtx of 9.3.4.2.5 without the offsets for component and size, by scan position: 16 values for each of the four
    /// states of the neighbouring sub-blocks and then the map of 4x4 blocks (table 9-50); five such groups for each scan.
    /// </summary>
    public static readonly byte[] SigContext = MakeSigContext();

    private static byte[] MakeSigContext()
    {
        ReadOnlySpan<byte> small = [0, 1, 4, 5, 2, 3, 4, 5, 6, 6, 8, 8, 7, 7, 8, 8];
        byte[] table = new byte[3 * 5 * 16];
        for (int scan = 0; scan < 3; scan++)
            for (int n = 0; n < 16; n++)
            {
                int position = Scan(2, scan)[n], x = position & 3, y = position >> 2, at = scan * 80 + n;
                table[at] = (byte)(x + y == 0 ? 2 : x + y < 3 ? 1 : 0);
                table[at + 16] = (byte)(y == 0 ? 2 : y == 1 ? 1 : 0);
                table[at + 32] = (byte)(x == 0 ? 2 : x == 1 ? 1 : 0);
                table[at + 48] = 2;
                table[at + 64] = small[position];
            }
        return table;
    }

    /// <summary>Position in z-order of a 4x4 block in a 64x64 block, indexed by y * 16 + x.</summary>
    public static readonly byte[] ZOrder = MakeZOrder();

    private static byte[] MakeZOrder()
    {
        byte[] table = new byte[256];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                for (int b = 0; b < 4; b++) table[y * 16 + x] |= (byte)((x >> b & 1) << 2 * b | (y >> b & 1) << 2 * b + 1);
        return table;
    }
}
