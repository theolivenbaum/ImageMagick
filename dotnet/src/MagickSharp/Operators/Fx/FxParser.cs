using System.Globalization;
using System.Numerics;

namespace MagickSharp.Operators.Fx;

/// <summary>
/// Translates an fx expression to postfix form. Port of the Translate* and Get* functions of MagickCore/fx.c, with the same
/// grammar. The first failure throws.
/// </summary>
internal sealed class FxParser
{
    private const int Unset = -2, MaxToken = 100, MaxDepth = 200;

    private readonly Image _image;
    private readonly int _imageCount;
    private readonly FxPropertyLookup? _properties;
    private readonly string _text;
    private readonly List<FxElement> _elements = [];
    private readonly List<string> _symbols = [];
    private readonly Stack<FxOp> _operators = new();
    private string _token = "";
    private int _position, _depth;

    private FxParser(Image image, int imageCount, string text, FxPropertyLookup? properties)
        => (_image, _imageCount, _text, _properties) = (image, imageCount, text, properties);

    /// <param name="image">Supplies artifacts and properties named in the expression.</param>
    public static (FxElement[] Elements, int Symbols) Parse(Image image, int imageCount, string text, FxPropertyLookup? properties)
    {
        FxParser parser = new(image, imageCount, text, properties);
        char limit = '\0';
        // Text without a statement, or one that ends with an empty one, says nothing.
        if (!parser.StatementList(";", ref limit)) return ([], 0);
        if (parser._depth != 0) throw parser.Error("unbalanced expression");
        if (limit is not ('\0' or ';')) throw parser.Error("expression ends early");
        return ([.. parser._elements], parser._symbols.Count);
    }

    private MagickException Error(string message)
    {
        ReadOnlySpan<char> rest = _text.AsSpan(Math.Min(_position, _text.Length));
        string at = rest.Length > 20 ? $"{rest[..20]}..." : rest.ToString();
        return new($"{message} at '{at}'");
    }

    private char Current => _position < _text.Length ? _text[_position] : '\0';
    private bool AtEnd => _position >= _text.Length;

    /// <summary>strchr(): the terminating zero belongs to every set.</summary>
    private static bool InSet(string set, char c) => c == '\0' || set.Contains(c);

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private void SkipSpaces()
    {
        while (Current is ' ' or (>= '\t' and <= '\r')) _position++;
    }

    private char Peek()
    {
        SkipSpaces();
        return Current;
    }

    private void Expect(char c)
    {
        if (Peek() != c) throw Error($"expected '{c}'");
        _position++;
    }

    private void Add(double value) => _elements.Add(new(FxOp.Null) { Value = value });
    private void Add(FxOp op) => _elements.Add(new(op is FxOp.Less or FxOp.LessEq or FxOp.Greater or FxOp.GreaterEq ? Comparison(op) : op));

    /// <summary>
    /// The original keeps literals in 80 bits and samples in 64, so a sample of exactly 102/255 is greater than "0.4". That
    /// shows in ordinary 8-bit images. Has the same effect: a comparison of a sample with a literal takes the side on which
    /// rounding to double moved the literal into account.
    /// </summary>
    private FxOp Comparison(FxOp op)
    {
        if (_elements.Count < 2) return op;
        FxElement a = _elements[^2], b = _elements[^1];
        if (b.Rounding != 0 && IsSample(a.Op))
            return (op, b.Rounding) switch
            {
                (FxOp.Greater, > 0) => FxOp.GreaterEq,
                (FxOp.LessEq, > 0) => FxOp.Less,
                (FxOp.GreaterEq, < 0) => FxOp.Greater,
                (FxOp.Less, < 0) => FxOp.LessEq,
                _ => op,
            };
        if (a.Rounding != 0 && b.Arguments == 0 && IsSample(b.Op))
            return (op, a.Rounding) switch
            {
                (FxOp.Less, > 0) => FxOp.LessEq,
                (FxOp.GreaterEq, > 0) => FxOp.Greater,
                (FxOp.LessEq, < 0) => FxOp.Less,
                (FxOp.Greater, < 0) => FxOp.GreaterEq,
                _ => op,
            };
        return op;
    }

    private static bool IsSample(FxOp op) => op is FxOp.U or FxOp.U0 or FxOp.V or FxOp.S or FxOp.P or FxOp.UP or FxOp.VP or FxOp.SP
        or FxOp.Red or FxOp.Green or FxOp.Blue or FxOp.Cyan or FxOp.Magenta or FxOp.Yellow or FxOp.Black or FxOp.Alpha;

    /// <summary>1 when the double nearest to a decimal literal is larger than the literal, -1 when it is smaller.</summary>
    private static int Rounding(ReadOnlySpan<char> literal, double value)
    {
        if (literal.Length > 40 || !double.IsNormal(value) || Math.Abs(value) is < 1e-30 or > 1e30) return 0;
        BigInteger digits = 0;
        int scale = 0, i = 0;
        bool fraction = false;
        for (; i < literal.Length && literal[i] is not ('e' or 'E'); i++)
        {
            if (literal[i] == '.') fraction = true;
            else if (char.IsAsciiDigit(literal[i]))
            {
                digits = digits * 10 + (literal[i] - '0');
                if (fraction) scale--;
            }
            else return 0;
        }
        if (i < literal.Length)
        {
            if (!int.TryParse(literal[(i + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int e) || Math.Abs(e) > 100) return 0;
            scale += e;
        }
        long bits = BitConverter.DoubleToInt64Bits(value);
        BigInteger mantissa = (bits & 0xFFFFFFFFFFFFFL) | 0x10000000000000L;
        int exponent = (int)(bits >> 52 & 0x7FF) - 1075;
        if (scale < 0) mantissa *= BigInteger.Pow(10, -scale);
        else digits *= BigInteger.Pow(10, scale);
        if (exponent < 0) digits <<= -exponent;
        else mantissa <<= exponent;
        return mantissa.CompareTo(digits);
    }

    private void AddAddressing(FxOp op, int index)
        => _elements.Add(new(op)
        {
            Index = index,
            Push = op is not (FxOp.Goto or FxOp.GotoCheck or FxOp.IfZeroGoto or FxOp.IfNotZeroGoto or FxOp.ClearStack),
        });

    private void AddColor(in PixelColor c)
        => _elements.Add(new(FxOp.Null)
        {
            Value = Quantum.Scale * c.Red,
            Color =
            [
                Quantum.Scale * c.Red, Quantum.Scale * c.Green, Quantum.Scale * c.Blue, Quantum.Scale * c.Black,
                c.HasAlpha ? Quantum.Scale * c.Alpha : 1.0,
            ],
        });

    private void Patch(int element, int target) => _elements[element] = _elements[element] with { Index = target };
    private void SetPush(int element, bool push) => _elements[element] = _elements[element] with { Push = push };

    /// <summary>Reads, but does not consume, a word.</summary>
    private void ReadToken()
    {
        int p = _position;
        _token = "";
        if (!char.IsAsciiLetter(Current)) return;
        if (StartsWith("icc-")) p = SkipLetters(p + 4);
        else if (StartsWith("device-")) p = SkipLetters(p + 7);
        else
        {
            p = SkipLetters(p);
            if (p < _text.Length && _text[p] == '_') p++;
            p = SkipLetters(p);
            while (p < _text.Length && char.IsAsciiDigit(_text[p])) p++;
        }
        if (p - _position >= MaxToken) throw Error("word too long");
        _token = _text[_position..p];
    }

    private bool StartsWith(string s) => _text.AsSpan(_position).StartsWith(s, StringComparison.OrdinalIgnoreCase);

    private int SkipLetters(int p)
    {
        while (p < _text.Length && char.IsAsciiLetter(_text[p])) p++;
        return p;
    }

    private bool PopOpen(FxOp op)
    {
        if (_operators.Count == 0 || _operators.Peek() != op) return false;
        _operators.Pop();
        return true;
    }

    private bool ReadQualifierDot()
    {
        if (Peek() != '.') return false;
        _position++;
        return true;
    }

    private int ReadChannelQualifier(FxOp op)
    {
        bool attribute = FxTables.IsAttribute(op);
        if (op is not (FxOp.U or FxOp.V or FxOp.P or FxOp.UP or FxOp.VP or FxOp.S) && !attribute) return FxChannel.None;
        ReadToken();
        foreach ((string name, int channel) in FxChannel.Names)
        {
            if (!Same(name, _token)) continue;
            if (attribute && FxChannel.IsVirtual(channel)) throw Error("this channel has no image attributes");
            _position += _token.Length;
            return channel;
        }
        return FxChannel.None;
    }

    /// <summary>Consumes an image attribute if the current token is one.</summary>
    private FxOp ReadAttribute()
    {
        for (FxOp a = FxOp.Depth; a < FxOp.AttributeEnd; a++)
        {
            if (!Same(FxTables.Attributes[a - FxOp.Depth].Name, _token)) continue;
            _position += _token.Length;
            if (a is not (FxOp.Page or FxOp.PrintSize or FxOp.Resolution)) return a;
            if (!ReadQualifierDot()) throw Error($"attribute '{_token}' needs a qualifier");
            ReadToken();
            int part = _token.ToLowerInvariant() switch { "x" => 1, "y" => 2, "width" => 3, "height" => 4, _ => 0 };
            if (part == 0 || part > 2 && a != FxOp.Page) throw Error($"invalid qualifier '{_token}'");
            _position += _token.Length;
            return (FxOp)((int)a + part);
        }
        return FxOp.AttributeEnd;
    }

    /// <summary>%[...]: a number from an image property.</summary>
    private bool TryProperty(bool date, out double value)
    {
        value = 0;
        if (Peek() != '%' || !StartsWith("%[")) return false;
        int p = _position + 2, level = 0;
        for (; p < _text.Length; p++)
        {
            if (_text[p] == '[') level++;
            else if (_text[p] == ']' && level-- == 0) break;
        }
        if (p >= _text.Length) throw Error("After '%[' expected ']'");
        string name = _text[_position..(p + 1)];
        if (name.Length > MaxToken) throw Error("Too much text between '%[' and ']'");
        string? text = _properties?.Invoke(_image, name);
        if (string.IsNullOrEmpty(text)) throw Error($"Unknown property '{name}'");
        int used = 0;
        if (date)
        {
            if (!TryDate(text, out value)) throw Error($"Function 'epoch' expected date property, found  '{text}'");
        }
        else if (!TryNumber(text, ref used, out value)) throw Error($"Property '{name}' text '{text}' is not a number");
        _position = p + 1;
        return true;
    }

    /// <summary>ISO 8601 to seconds since 1970, without fractions; a time without zone is local.</summary>
    private static bool TryDate(string text, out double seconds)
    {
        seconds = 0;
        ReadOnlySpan<char> s = text.AsSpan().Trim();
        int fraction = s.IndexOf('.');
        if (fraction > 0)
        {
            int end = fraction + 1;
            while (end < s.Length && char.IsAsciiDigit(s[end])) end++;
            s = string.Concat(s[..fraction], s[end..]);
        }
        string[] formats = ["yyyy-M-dTH:m:sK", "yyyy-M-dTH:m:s"];
        if (!DateTimeOffset.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset t))
            return false;
        seconds = t.ToUnixTimeSeconds();
        return true;
    }

    /// <summary>strtod(): decimal with exponent, or a hexadecimal integer.</summary>
    private static bool TryNumber(string text, ref int position, out double value)
    {
        value = 0;
        int p = position;
        while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        int start = p;
        if (p < text.Length && text[p] is '+' or '-') p++;
        ReadOnlySpan<char> s = text.AsSpan(p);
        if (s.Length > 2 && s[0] == '0' && s[1] is 'x' or 'X' && char.IsAsciiHexDigit(s[2]))
        {
            int n = 2;
            for (; n < s.Length && char.IsAsciiHexDigit(s[n]); n++)
                value = value * 16.0 + (char.IsAsciiDigit(s[n]) ? s[n] - '0' : (s[n] | 0x20) - 'a' + 10);
            if (text[start] == '-') value = -value;
            position = p + n;
            return true;
        }
        int digits = 0;
        for (; p < text.Length && char.IsAsciiDigit(text[p]); p++) digits++;
        if (p < text.Length && text[p] == '.')
            for (p++; p < text.Length && char.IsAsciiDigit(text[p]); p++) digits++;
        if (digits == 0) return false;
        if (p < text.Length && text[p] is 'e' or 'E')
        {
            int q = p + 1;
            if (q < text.Length && text[q] is '+' or '-') q++;
            if (q < text.Length && char.IsAsciiDigit(text[q]))
            {
                while (q < text.Length && char.IsAsciiDigit(text[q])) q++;
                p = q;
            }
        }
        position = p;
        return double.TryParse(text.AsSpan(start, p - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>A number with an optional SI prefix ("2k", "3Mi", "5c").</summary>
    private bool TryNumberWithPrefix(out double value)
    {
        if (!TryNumber(_text, ref _position, out value)) return false;
        const string prefixes = "yzafpnum.kMGTPEZY";
        char c = Current;
        int i = prefixes.IndexOf(c);
        double power = i >= 0 && c != '.' ? i * 3 - 24 : c switch { 'c' => -2, 'h' => 2, 'K' => 3, _ => 0 };
        if (power == 0.0) return true;
        _position++;
        if (Current == 'i')
        {
            value *= Math.Pow(2.0, power / 0.3);
            _position++;
        }
        else value *= Math.Pow(10.0, power);
        return true;
    }

    /// <summary>A colour name or function such as rgb(…). Consumes nothing unless it returns true.</summary>
    private bool TryNamedColor(out PixelColor color)
    {
        string space = _token[^1] is 'a' or 'A' ? _token[..^1] : _token;
        if (!Same(space, "gray") && ColorParser.TryParse(_token, out color))
        {
            _position += _token.Length;
            return true;
        }
        color = default;
        if (!OptionParser.TryEnum(space, out Colorspace _) && !Same(space, "icc-color")
            && !space.StartsWith("device-", StringComparison.OrdinalIgnoreCase)) return false;
        int p = _position + _token.Length;
        while (p < _text.Length && char.IsWhiteSpace(_text[p])) p++;
        if (p >= _text.Length || _text[p] != '(') throw Error("colorspace but not a valid color with '(...)'");
        int close = _text.IndexOf(')', p);
        if (close < 0) throw Error("constant color without ')'");
        if (close + 1 - _position > MaxToken) throw Error("constant color too long");
        if (!ColorParser.TryParse(_text[_position..(close + 1)], out color)) return false;
        _position = close + 1;
        return true;
    }

    private void HexColor()
    {
        int p = _position + 1;
        while (p < _text.Length && char.IsAsciiHexDigit(_text[p])) p++;
        if (p < _text.Length && char.IsAsciiLetter(_text[p]) || p - _position >= MaxToken
            || !ColorParser.TryParse(_text[_position..p], out PixelColor color)) throw Error("bad hex color");
        AddColor(color);
        _position = p;
    }

    /// <summary>A function call or an image reference with its qualifiers. The name is the current token.</summary>
    private void Function(FxOp f)
    {
        string name = FxTables.Functions[f - FxOp.Abs].Name;
        int expected = FxTables.Arguments(f), wanted = expected;
        FxOp open = FxOp.OpenParen;
        char limit = ')', close = ')';
        string limits = ",)";
        _position += _token.Length;
        switch (f)
        {
            case FxOp.P or FxOp.U:
            {
                char c = Peek();
                (limit, close) = (']', ']');
                if (c == '[' || c == '{' && f == FxOp.P)
                {
                    _position++;
                    (open, limits, limit, close) = c == '[' ? (FxOp.OpenBracket, ",]", ']', ']') : (FxOp.OpenBrace, ",}", '}', '}');
                }
                else wanted = 0;
                break;
            }
            case FxOp.V or FxOp.S:
                wanted = 0;
                open = FxOp.OpenBracket;
                (limit, close) = (']', ']');
                break;
            default: Expect('('); break;
        }
        _operators.Push(open);
        int textStart = _position, textLength = 0;
        int start = _elements.Count, first = Unset, second = Unset, third = Unset, found = 0;
        if (f == FxOp.Do) AddAddressing(FxOp.Goto, Unset);
        if (f == FxOp.Epoch)
        {
            if (!TryProperty(date: true, out double seconds)) throw Error("Function 'epoch' expected date property");
            Add(seconds);
            Expect(')');
            PopOpen(open);
            return;
        }
        while (wanted > 0)
        {
            bool one = StatementList(limits, ref limit);
            if (!one)
            {
                if (AtEnd) throw Error($"{name}() expected ')'");
                if (limit == '\0') break;
                if (f is FxOp.P or FxOp.S or FxOp.If)
                {
                    Add(0.0);
                    one = true;
                }
            }
            if (!InSet(limits, limit)) throw Error($"{name}() found '{limit}' after an argument");
            if (one)
            {
                found++;
                wanted--;
            }
            switch (found)
            {
                case 1:
                    if (first != Unset) throw Error($"{name}() argument is missing");
                    first = _elements.Count;
                    if (f == FxOp.If) AddAddressing(FxOp.IfZeroGoto, Unset);
                    else if (f is FxOp.While or FxOp.Do)
                    {
                        AddAddressing(FxOp.IfZeroGoto, Unset);
                        AddAddressing(FxOp.ClearStack, Unset);
                    }
                    else if (f == FxOp.For) SetPush(first - 1, false);
                    break;
                case 2:
                    if (second != Unset) throw Error($"{name}() argument is missing");
                    second = _elements.Count;
                    if (f is FxOp.While or FxOp.Do)
                    {
                        SetPush(second - 1, false);
                        AddAddressing(FxOp.GotoCheck, f == FxOp.While ? start : start + 1);
                    }
                    else if (f == FxOp.For)
                    {
                        AddAddressing(FxOp.IfZeroGoto, Unset);
                        SetPush(second, true);
                        AddAddressing(FxOp.ClearStack, Unset);
                    }
                    else if (f == FxOp.If) AddAddressing(FxOp.Goto, Unset);
                    break;
                case 3:
                    if (third != Unset) throw Error($"{name}() argument is missing");
                    if (f == FxOp.For)
                    {
                        SetPush(_elements.Count - 1, false);
                        AddAddressing(FxOp.GotoCheck, first);
                    }
                    third = _elements.Count;
                    break;
            }
            if (limit == close)
            {
                textLength = _position - textStart - 1;
                break;
            }
        }
        if (limit != '\0' && limit != close && limit != ',') throw Error($"{name}() expected '{close}', found '{limit}'");
        if (f is FxOp.P or FxOp.S or FxOp.U or FxOp.Channel)
            for (; found < expected; found++) Add(0.0);
        if (found != expected) throw Error($"{name}() expects {expected} arguments, found {found}");
        if (f is not (FxOp.S or FxOp.V) && expected == 0)
        {
            limit = close;
            Expect(')');
        }
        if (limit != close) throw Error($"{name}() does not end with '{close}'");
        if (!PopOpen(open)) throw Error($"{name}() is unbalanced");

        int channel = FxChannel.None;
        FxOp attribute = FxOp.AttributeEnd;
        if (ReadQualifierDot())
        {
            bool position = false;
            if (f is FxOp.U or FxOp.V or FxOp.S)
            {
                ReadToken();
                if (Same(_token, "p"))
                {
                    Function(FxOp.P);
                    FxElement p = _elements[^1];
                    if (p.Op != FxOp.P) throw Error($"{name} is not followed by a position");
                    position = true;
                    channel = p.Channel;
                    close = p.Relative ? ']' : '}';
                    _elements.RemoveAt(_elements.Count - 1);
                    f = f switch { FxOp.U => FxOp.UP, FxOp.V => FxOp.VP, _ => FxOp.SP };
                }
            }
            if (channel == FxChannel.None) channel = ReadChannelQualifier(f);
            if (channel == FxChannel.None && f is FxOp.U or FxOp.V or FxOp.S)
            {
                ReadToken();
                if (_token.Length > 0) attribute = ReadAttribute();
            }
            if (ReadQualifierDot() && channel == FxChannel.None && attribute != FxOp.AttributeEnd) channel = ReadChannelQualifier(f);
            if (!position && attribute == FxOp.AttributeEnd && channel is FxChannel.None or FxChannel.Composite)
                throw Error($"{name}: bad qualifier '{_token}'");
            if (FxChannel.IsHsl(channel) && attribute != FxOp.AttributeEnd) throw Error("this channel has no image attributes");
        }
        if (attribute != FxOp.AttributeEnd && channel != FxChannel.None
            && (!FxTables.IsPerChannel(attribute) || FxChannel.IsVirtual(channel)))
            throw Error("image attribute with a channel qualifier");

        switch (f)
        {
            case FxOp.While: Patch(first, second + 1); break;
            case FxOp.Do:
                Patch(start, first + 1);
                Patch(first, second + 1);
                break;
            case FxOp.For: Patch(second, third); break;
            case FxOp.If:
                Patch(first, second + 1);
                Patch(second, third);
                break;
            default:
                if (f == FxOp.U && attribute == FxOp.AttributeEnd && _elements[^1] is { Op: FxOp.Null, Color: null, Value: 0.0 })
                {
                    _elements.RemoveAt(_elements.Count - 1);
                    f = FxOp.U0;
                }
                FxElement e = new(f);
                if (f is FxOp.P or FxOp.U or FxOp.U0 or FxOp.UP or FxOp.V or FxOp.VP or FxOp.S or FxOp.SP)
                    e = e with { Relative = close == ']', Channel = channel, Attribute = attribute };
                _elements.Add(e);
                break;
        }
        if (textLength > 0) _elements[^1] = _elements[^1] with { Text = _text.Substring(textStart, textLength) };
    }

    /// <summary>
    /// Returns false when there is no operand. A user symbol is not emitted yet, because an assignment may follow.
    /// </summary>
    private bool Operand(out bool isSymbol, out bool isNew, out int symbol, ref bool clearStack)
    {
        (isSymbol, isNew, symbol) = (false, false, Unset);
        SkipSpaces();
        if (AtEnd) return false;
        ReadToken();
        if (_token.Length == 0)
        {
            FxOp op = Current switch
            {
                '-' => FxOp.UnaryMinus, '+' => FxOp.UnaryPlus, '~' => FxOp.BitNot, '!' => FxOp.LogicalNot, '(' => FxOp.OpenParen,
                _ => FxOp.Null,
            };
            if (op == FxOp.OpenParen)
            {
                char limit = '\0';
                _operators.Push(op);
                _position++;
                if (!Expression(")", ref limit, ref clearStack)) throw Error("Empty expression in parentheses");
                if (limit != ')') throw Error("'(' but no ')'");
                if (!PopOpen(FxOp.OpenParen)) throw Error("unbalanced parentheses");
                return true;
            }
            if (FxTables.IsUnaryPrefix(op))
            {
                _operators.Push(op);
                _position++;
                SkipSpaces();
                if (AtEnd) return false;
                if (_depth >= MaxDepth) throw Error("expression too deeply nested");
                _depth++;
                bool ok = Operand(out isSymbol, out isNew, out symbol, ref clearStack);
                _depth--;
                if (!ok) throw Error("After unary, bad operand");
                if (isNew) throw Error("After unary, NewUserSymbol");
                if (isSymbol) AddAddressing(FxOp.CopyFrom, symbol);
                (isSymbol, symbol) = (false, Unset);
                return true;
            }
            if (Current == '#')
            {
                HexColor();
                return true;
            }
            int start = _position;
            if (TryNumberWithPrefix(out double number) || TryProperty(date: false, out number))
            {
                _elements.Add(new(FxOp.Null) { Value = number, Rounding = Rounding(_text.AsSpan(start, _position - start), number) });
                return true;
            }
            throw Error("Expected operand");
        }
        foreach ((string name, double value) in FxTables.Constants)
        {
            if (!Same(name, _token)) continue;
            Add(value);
            _position += _token.Length;
            return true;
        }
        for (FxOp f = FxOp.Abs; f < FxOp.FunctionEnd; f++)
        {
            if (!Same(FxTables.Functions[f - FxOp.Abs].Name, _token)) continue;
            if (f == FxOp.V && _imageCount < 2) throw Error("Symbol 'v' but fewer than two images");
            if (f is FxOp.U0 or FxOp.UP or FxOp.SP or FxOp.VP) throw Error($"Function '{_token}' not permitted");
            if (f is FxOp.Do or FxOp.For or FxOp.If or FxOp.While) clearStack = true;
            Function(f);
            return true;
        }
        FxOp attribute = ReadAttribute();
        if (attribute != FxOp.AttributeEnd)
        {
            Add(attribute);
            if (FxTables.IsPerChannel(attribute) && ReadQualifierDot())
            {
                int channel = ReadChannelQualifier(attribute);
                if (channel == FxChannel.None) throw Error("Bad channel qualifier");
                _elements[^1] = _elements[^1] with { Channel = channel };
            }
            return true;
        }
        int s = Array.FindIndex(FxTables.Symbols, x => Same(x, _token));
        if (s >= 0)
        {
            Add((FxOp)((int)FxOp.Hue + s));
            _position += _token.Length;
            return true;
        }
        if (TryNamedColor(out PixelColor color))
        {
            AddColor(color);
            return true;
        }
        if (_image.Attributes.Artifacts.TryGetValue(_token, out string? artifact))
        {
            int used = 0;
            if (!TryNumber(artifact, ref used, out double value)) throw Error($"Artifact '{_token}' has value '{artifact}', not a number,");
            Add(value);
            _position += _token.Length;
            return true;
        }
        if (_token.Length < 2 || !_token.All(char.IsAsciiLetter)) throw Error("Expected operand");
        isSymbol = true;
        symbol = _symbols.FindIndex(x => Same(x, _token));
        if (symbol < 0)
        {
            isNew = true;
            symbol = _symbols.Count;
            _symbols.Add(_token);
        }
        _position += _token.Length;
        return true;
    }

    private FxOp ReadOperator()
    {
        SkipSpaces();
        FxOp op = 0;
        while (op < FxOp.Null && !StartsWith(FxTables.Operators[(int)op].Text)) op++;
        if (op is FxOp.Null or (>= FxOp.OpenParen and <= FxOp.CloseBrace)) throw Error("Expected operator");
        while (_operators.Count > 0)
        {
            FxOp top = _operators.Peek();
            if (top is FxOp.OpenParen or FxOp.Assign || FxTables.IsInPlace(top)
                || FxTables.Operators[(int)top].Precedence < FxTables.Operators[(int)op].Precedence) break;
            Add(top);
            _operators.Pop();
        }
        _operators.Push(op);
        _position += FxTables.Operators[(int)op].Text.Length;
        return op;
    }

    private void Ternary(ref int query, ref int colon)
    {
        if (_operators.Count == 0) return;
        if (_operators.Peek() == FxOp.Query)
        {
            if (query != Unset) throw Error("Already have '?' in sub-expression");
            _operators.Pop();
            query = _elements.Count;
            AddAddressing(FxOp.IfZeroGoto, Unset);
        }
        else if (_operators.Peek() == FxOp.Colon)
        {
            if (query == Unset) throw Error("Need '?' in sub-expression");
            _operators.Pop();
            colon = _elements.Count;
            SetPush(colon - 1, true);
            AddAddressing(FxOp.Goto, Unset);
        }
    }

    /// <summary>
    /// Translates up to a character of <paramref name="limits"/>, which is consumed and returned in
    /// <paramref name="limit"/>. Returns false when there is no expression.
    /// </summary>
    private bool Expression(string limits, ref char limit, ref bool clearStack)
    {
        int query = Unset, colon = Unset;
        if (_depth >= MaxDepth) throw Error("expression too deeply nested");
        _depth++;
        limit = '\0';
        SkipSpaces();
        if (InSet(limits, Current))
        {
            limit = Current;
            if (!AtEnd) _position++;
            _depth--;
            return false;
        }
        FxOp op = FxOp.Null;
        if (!Operand(out bool isSymbol, out bool isNew, out int symbol, ref clearStack)) return false;
        SkipSpaces();
        while (!InSet(limits, Current))
        {
            op = ReadOperator();
            bool assign = op == FxOp.Assign, update = FxTables.IsInPlace(op), step = op is FxOp.PlusPlus or FxOp.SubSub;
            SkipSpaces();
            if (isNew && !assign) throw Error($"Expected assignment after new UserSymbol '{_token}'");
            if (!isSymbol && (assign || update)) throw Error($"Attempted {(assign ? "assignment" : "update")} to non-UserSymbol '{_token}'");
            if (isSymbol && (assign || update) && !step)
            {
                if (!Expression(limits, ref limit, ref clearStack)) return false;
                if (AtEnd || InSet(limits, limit)) break;
            }
            if (isSymbol && !assign && !update && symbol != Unset)
            {
                AddAddressing(FxOp.CopyFrom, symbol);
                symbol = Unset;
            }
            if (isSymbol)
                while (_operators.Count > 0 && FxTables.IsUnaryPrefix(_operators.Peek())) Add(_operators.Pop());
            Ternary(ref query, ref colon);
            if (colon != Unset)
            {
                if (!Expression(",);", ref limit, ref clearStack)) return false;
                break;
            }
            if (InSet(limits, Current))
            {
                if (step) break;
                throw Error("Expected operand after operator");
            }
            if (step) throw Error("'++' and '--' must be the final operators in an expression");
            if (!Operand(out isSymbol, out isNew, out int next, ref clearStack)) throw Error("Expected operand");
            SkipSpaces();
            if (isNew) throw Error($"NewUserSymbol '{_token}' after non-assignment operator");
            if (isSymbol)
            {
                AddAddressing(FxOp.CopyFrom, next);
                next = Unset;
            }
            symbol = next;
        }
        bool wasAssign = op == FxOp.Assign, wasUpdate = FxTables.IsInPlace(op);
        if (isSymbol && !wasAssign && !wasUpdate && symbol != Unset)
        {
            if (isNew) throw Error($"NewUserSymbol '{_token}' needs assignment operator");
            AddAddressing(FxOp.CopyFrom, symbol);
        }
        if (!AtEnd && limit == '\0' && InSet(limits, Current))
        {
            limit = Current;
            _position++;
        }
        while (_operators.Count > 0)
        {
            FxOp top = _operators.Peek();
            if (top is FxOp.OpenParen or FxOp.OpenBracket or FxOp.OpenBrace || top == FxOp.Assign && !wasAssign
                || FxTables.IsInPlace(top) && !wasUpdate) break;
            _operators.Pop();
            if (top == FxOp.Assign || FxTables.IsInPlace(top))
            {
                if (symbol < 0) throw Error("Assignment to unknown user symbol");
                AddAddressing(top == FxOp.Assign ? FxOp.CopyTo : top, symbol);
                break;
            }
            Add(top);
        }
        if (query != Unset)
        {
            clearStack = true;
            if (colon == Unset) throw Error("'?' without ':'");
            Patch(query, colon + 1);
            Patch(colon, _elements.Count);
        }
        _depth--;
        if (_depth == 0 && clearStack)
        {
            AddAddressing(FxOp.ClearStack, Unset);
            clearStack = false;
        }
        return true;
    }

    private bool StatementList(string limits, ref char limit)
    {
        if (!limits.Contains(';')) limits += ";";
        while (true)
        {
            bool clearStack = false;
            SkipSpaces();
            if (AtEnd || !Expression(limits, ref limit, ref clearStack)) return false;
            if (limit == ';') SetPush(_elements.Count - 1, false);
            if (AtEnd || limit != ';') return true;
        }
    }
}
