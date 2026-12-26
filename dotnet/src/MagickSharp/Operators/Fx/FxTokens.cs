namespace MagickSharp.Operators.Fx;

/// <summary>
/// Everything a compiled fx expression can contain. The order matches MagickCore/fx.c, where the parser takes the first
/// table entry that matches.
/// </summary>
internal enum FxOp : byte
{
    AddEq, SubtractEq, MultiplyEq, DivideEq, PlusPlus, SubSub, Add, Subtract, Multiply, Divide, Modulus, UnaryPlus, UnaryMinus,
    ShiftLeft, ShiftRight, Eq, NotEq, LessEq, GreaterEq, Less, Greater, LogicalAnd, LogicalOr, LogicalNot, BitAnd, BitOr, BitNot,
    Pow, Query, Colon, OpenParen, CloseParen, OpenBracket, CloseBracket, OpenBrace, CloseBrace, Assign,
    /// <summary>A constant.</summary>
    Null,

    Abs, Acosh, Acos, Airy, Alt, Asinh, Asin, Atanh, Atan2, Atan, Ceil, Channel, Clamp, Cosh, Cos, Debug, Drc, Erf, Epoch, Exp,
    Floor, Gauss, Gcd, Hypot, Int, IsNan, J0, J1, Jinc, Ln, Log2, Log, MagickTime, Max, Min, Mod, Not, Power, Rand, Round, Sign,
    Sinc, Sinh, Sin, Sqrt, Squish, Tanh, Tan, Trunc, Do, For, If, While, U, U0, UP, S, V, P, SP, VP,
    FunctionEnd,

    Depth, Extent, Kurtosis, Maxima, Mean, Median, Minima, Page, PageX, PageY, PageWidth, PageHeight, PrintSize, PrintSizeX,
    PrintSizeY, Quality, Resolution, ResolutionX, ResolutionY, Skewness, StandardDeviation, Height, Count, Index, Width, BitDepth,
    AttributeEnd,

    Hue, Intensity, Lightness, Luma, Luminance, Saturation, Alpha, Blue, Cyan, Green, CoordI, CoordJ, Black, Magenta, Opacity,
    Red, Yellow,
    SymbolEnd,

    Goto, GotoCheck, IfZeroGoto, IfNotZeroGoto, CopyFrom, CopyTo, ClearStack,
}

/// <summary>Channel qualifiers beyond the real channels 0..4 (R G B K A).</summary>
internal static class FxChannel
{
    public const int None = -1, This = -2, Hue = -3, Saturation = -4, Lightness = -5, Intensity = -6, Composite = 64, Alpha = 4, Meta = PixelStatistics.FirstMeta;

    public static bool IsVirtual(int channel) => channel is Hue or Saturation or Lightness or Intensity;
    public static bool IsHsl(int channel) => channel is Hue or Saturation or Lightness;

    /// <summary>Names in search order.</summary>
    public static readonly (string Name, int Channel)[] Names =
    [
        ("r", 0), ("g", 1), ("b", 2), ("c", 0), ("m", 1), ("y", 2), ("k", 3), ("a", Alpha), ("o", Alpha), ("hue", Hue),
        ("saturation", Saturation), ("lightness", Lightness), ("intensity", Intensity), ("all", Composite), ("this", This),
    ];
}

internal static class FxTables
{
    public readonly record struct Operator(string Text, int Precedence, int Arguments);
    public readonly record struct Function(string Name, int Arguments);

    /// <summary>Indexed by <see cref="FxOp"/>.</summary>
    public static readonly Operator[] Operators =
    [
        new("+=", 12, 1), new("-=", 12, 1), new("*=", 13, 1), new("/=", 13, 1), new("++", 12, 0), new("--", 12, 0),
        new("+", 12, 2), new("-", 12, 2), new("*", 13, 2), new("/", 13, 2), new("%", 13, 2), new("+", 14, 1), new("-", 14, 1),
        new("<<", 11, 2), new(">>", 11, 2), new("==", 9, 2), new("!=", 9, 2), new("<=", 10, 2), new(">=", 10, 2), new("<", 10, 2),
        new(">", 10, 2), new("&&", 6, 2), new("||", 5, 2), new("!", 16, 1), new("&", 8, 2), new("|", 7, 2), new("~", 16, 1),
        new("^", 15, 2), new("?", 4, 1), new(":", 4, 1), new("(", 0, 0), new(")", 0, 0), new("[", 0, 0), new("]", 0, 0),
        new("{", 0, 0), new("}", 0, 0), new("=", 3, 1),
    ];

    /// <summary>Indexed by <see cref="FxOp"/> minus <see cref="FxOp.Abs"/>.</summary>
    public static readonly Function[] Functions =
    [
        new("abs", 1), new("acosh", 1), new("acos", 1), new("airy", 1), new("alt", 1), new("asinh", 1), new("asin", 1),
        new("atanh", 1), new("atan2", 2), new("atan", 1), new("ceil", 1), new("channel", 5), new("clamp", 1), new("cosh", 1),
        new("cos", 1), new("debug", 1), new("drc", 2), new("erf", 1), new("epoch", 1), new("exp", 1), new("floor", 1),
        new("gauss", 1), new("gcd", 2), new("hypot", 2), new("int", 1), new("isnan", 1), new("j0", 1), new("j1", 1),
        new("jinc", 1), new("ln", 1), new("logtwo", 1), new("log", 1), new("magicktime", 0), new("max", 2), new("min", 2),
        new("mod", 2), new("not", 1), new("pow", 2), new("rand", 0), new("round", 1), new("sign", 1), new("sinc", 1),
        new("sinh", 1), new("sin", 1), new("sqrt", 1), new("squish", 1), new("tanh", 1), new("tan", 1), new("trunc", 1),
        new("do", 2), new("for", 3), new("if", 3), new("while", 2), new("u", 1), new("u0", 0), new("up", 3), new("s", 0),
        new("v", 0), new("p", 2), new("sp", 2), new("vp", 2),
    ];

    /// <summary>Indexed by <see cref="FxOp"/> minus <see cref="FxOp.Depth"/>.</summary>
    public static readonly (string Name, bool PerChannel)[] Attributes =
    [
        ("depth", true), ("extent", false), ("kurtosis", true), ("maxima", true), ("mean", true), ("median", true), ("minima", true),
        ("page", false), ("page.x", false), ("page.y", false), ("page.width", false), ("page.height", false), ("printsize", false),
        ("printsize.x", false), ("printsize.y", false), ("quality", false), ("resolution", false), ("resolution.x", false),
        ("resolution.y", false), ("skewness", true), ("standard_deviation", true), ("h", false), ("n", false), ("t", false),
        ("w", false), ("z", false),
    ];

    /// <summary>Indexed by <see cref="FxOp"/> minus <see cref="FxOp.Hue"/>.</summary>
    public static readonly string[] Symbols =
    [
        "hue", "intensity", "lightness", "luma", "luminance", "saturation", "a", "b", "c", "g", "i", "j", "k", "m", "o", "r", "y",
    ];

    public static readonly (string Name, double Value)[] Constants =
    [
        ("epsilon", Quantum.Epsilon), ("e", Math.E), ("opaque", 1.0), ("phi", 1.61803398874989484820458683436563811),
        ("pi", Math.PI), ("quantumrange", Quantum.Range), ("quantumscale", Quantum.Scale), ("transparent", 0.0),
        ("MaxRGB", Quantum.Range),
    ];

    public static bool IsAttribute(FxOp op) => op is >= FxOp.Depth and < FxOp.AttributeEnd;
    public static bool IsPerChannel(FxOp attribute) => Attributes[attribute - FxOp.Depth].PerChannel;
    public static bool IsInPlace(FxOp op) => op <= FxOp.SubSub;
    public static bool IsUnaryPrefix(FxOp op) => op is FxOp.UnaryMinus or FxOp.UnaryPlus or FxOp.BitNot or FxOp.LogicalNot;

    /// <summary>How many values an element takes from the stack.</summary>
    public static int Arguments(FxOp op) => op switch
    {
        < FxOp.Null => Operators[(int)op].Arguments,
        > FxOp.Null and < FxOp.FunctionEnd => Functions[op - FxOp.Abs].Arguments,
        FxOp.IfZeroGoto or FxOp.IfNotZeroGoto or FxOp.CopyTo => 1,
        _ => 0,
    };
}

/// <summary>One step of a compiled expression.</summary>
internal record struct FxElement(FxOp Op)
{
    public int Arguments = FxTables.Arguments(Op);

    /// <summary>Whether the result goes on the stack; otherwise it only stays in the accumulator.</summary>
    public bool Push = true;

    /// <summary>p[dx,dy] as opposed to p{x,y}.</summary>
    public bool Relative = false;

    /// <summary>Jump target or user symbol.</summary>
    public int Index = 0;
    public int Channel = FxChannel.None;
    public FxOp Attribute = FxOp.AttributeEnd;

    /// <summary>The constant; for a colour the red component, with one value per channel in <see cref="Color"/>.</summary>
    public double Value = 0.0;
    public double[]? Color = null;

    /// <summary>For a literal: 1 when <see cref="Value"/> was rounded up from the text, -1 when down.</summary>
    public int Rounding = 0;

    /// <summary>Source text of the argument, for debug().</summary>
    public string? Text = null;
}
