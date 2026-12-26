namespace MagickSharp.Coders.Lossy;

/// <summary>Where the probabilities of LZMA lie in one array, and its state machine.</summary>
internal static class LzmaModel
{
    internal const int States = 12, PositionStates = 16, MinMatch = 2, MaxMatch = 273;
    internal const ushort Even = 1 << 10;

    internal const int IsMatch = 0, IsRep = IsMatch + States * PositionStates, IsRep0 = IsRep + States, IsRep1 = IsRep0 + States, IsRep2 = IsRep1 + States,
        IsLongRep = IsRep2 + States, Slots = IsLongRep + States * PositionStates, Special = Slots + 4 * 64, Align = Special + 128,
        MatchLength = Align + 16, RepLength = MatchLength + LengthSize, Literals = RepLength + LengthSize;

    // Lengths: two choices, 16 times 8 low and middle ones, and 256 high ones.
    internal const int LengthLow = 2, LengthMiddle = LengthLow + PositionStates * 8, LengthHigh = LengthMiddle + PositionStates * 8, LengthSize = LengthHigh + 256;

    internal const int Size = Literals + (0x300 << 4);

    internal static int AfterLiteral(int state) => state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
    internal static int AfterMatch(int state) => state < 7 ? 7 : 10;
    internal static int AfterRep(int state) => state < 7 ? 8 : 11;
    internal static int AfterShortRep(int state) => state < 7 ? 9 : 11;
}
