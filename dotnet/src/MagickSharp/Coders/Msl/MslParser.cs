using System.Text;

namespace MagickSharp.Coders;

/// <summary>Receives the elements of a script as they are parsed.</summary>
internal interface IMslSink
{
    void Start(string name, List<(string Name, string Value)> attributes);
    void End(string name);
    void Text(string text);
    /// <summary>A syntax error, which ends the script.</summary>
    void Malformed(string message);
    /// <summary>An error was reported: the rest of the line is still run, but nothing after it.</summary>
    bool HasError { get; }
    /// <summary>An error or a warning was reported: an unfinished script is not complained about any more.</summary>
    bool HasMessage { get; }
}

/// <summary>
/// The XML of a script as the original has it parsed by libxml2: line by line with a blank between them, run while it is read,
/// and with the same messages about syntax errors. Entities of the document itself are expanded within limits; nothing outside
/// of it is ever read.
/// </summary>
internal sealed class MslParser
{
    /// <summary>Nested entities, and characters that all entities together may expand to.</summary>
    private const int MaxDepth = 40, MaxExpansion = 10_000_000;
    /// <summary>The longest piece of a line that the original reads at once.</summary>
    private const int MaxPiece = 4095;

    private readonly IMslSink _sink;
    private readonly Dictionary<string, string?> _entities = new(StringComparer.Ordinal);
    private readonly bool _expandAttributes;
    private readonly List<int> _pieces = [];
    private readonly Stack<string> _open = new();
    private Encoding _encoding = Encoding.UTF8;
    private int _expansion;

    /// <summary>The document or the entity being read, one character per byte.</summary>
    private string _s = "";
    private int _p, _depth;
    private bool _limited;

    /// <summary>Ends parsing; everything there is to say has been reported.</summary>
    private sealed class DoneException : Exception;

    private MslParser(IMslSink sink, bool expandAttributes) => (_sink, _expandAttributes) = (sink, expandAttributes);

    public static void Parse(ReadOnlySpan<byte> data, IMslSink sink, bool expandAttributes)
    {
        MslParser p = new(sink, expandAttributes);
        p._s = p.JoinLines(data);
        try { p.Document(); }
        catch (DoneException) { }
    }

    /// <summary>ReadBlobString(): lines without their ends, cut at a zero, and with a blank after each; empty ones are left out.</summary>
    private string JoinLines(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) data = data[3..];
        StringBuilder b = new(data.Length + 16);
        while (!data.IsEmpty)
        {
            ReadOnlySpan<byte> piece = data[..Math.Min(data.Length, MaxPiece)];
            int end = piece.IndexOf((byte)'\n');
            if (end >= 0) piece = piece[..(end + 1)];
            data = data[piece.Length..];
            int zero = piece.IndexOf((byte)0);
            if (zero >= 0) piece = piece[..zero];
            piece = piece.TrimEnd("\r\n"u8);
            if (piece.IsEmpty) continue;
            b.Append(Encoding.Latin1.GetString(piece)).Append(' ');
            _pieces.Add(b.Length);
        }
        return b.ToString();
    }

    private DoneException Error(string message)
    {
        // The input ended because of an earlier error, so that this one is never seen.
        if (_p < _s.Length || !Quiet) _sink.Malformed(message);
        return new DoneException();
    }

    private bool Quiet => _limited || _sink.HasMessage;

    /// <summary>Called after everything that may have run something: after an error only the rest of its line follows.</summary>
    private void Check()
    {
        if (_limited || _depth > 0 || !_sink.HasError) return;
        int i = _pieces.BinarySearch(_p);
        int end = _pieces[Math.Min(i < 0 ? ~i : i, _pieces.Count - 1)];
        _s = _s[..end];
        _limited = true;
    }

    private static bool Blank(char c) => c is ' ' or '\t' or '\n' or '\r';
    private char Current => _p < _s.Length ? _s[_p] : '\0';
    private bool At(string token) => string.CompareOrdinal(_s, _p, token, 0, token.Length) == 0;

    private bool Accept(string token)
    {
        if (!At(token)) return false;
        _p += token.Length;
        return true;
    }

    private bool SkipBlanks()
    {
        int from = _p;
        while (_p < _s.Length && Blank(_s[_p])) _p++;
        return _p > from;
    }

    /// <summary>A name, or null.</summary>
    private string? Name()
    {
        int start = _p;
        while (_p < _s.Length && (char.IsAsciiLetterOrDigit(_s[_p]) || _s[_p] is '_' or ':' or '-' or '.' || _s[_p] >= 0x80)) _p++;
        if (_p > start && !char.IsAsciiDigit(_s[start]) && _s[start] is not ('-' or '.')) return _s[start.._p];
        _p = start;
        return null;
    }

    private void Document()
    {
        if (At("<?xml") && _s.Length > 5 && Blank(_s[5])) Declaration();
        bool typed = false;
        while (true)
        {
            SkipBlanks();
            if (_p >= _s.Length)
            {
                if (!Quiet) _sink.Malformed("Extra content at the end of the document");
                return;
            }
            if (Miscellaneous()) continue;
            if (!typed && Accept("<!DOCTYPE"))
            {
                typed = true;
                DocumentType();
                continue;
            }
            break;
        }
        if (_s[_p] != '<') throw Error("Document is empty");
        Element();
        Content();
        while (true)
        {
            SkipBlanks();
            if (_p >= _s.Length) return;
            if (!Miscellaneous()) throw Error("Extra content at the end of the document");
        }
    }

    /// <summary>A comment or a processing instruction.</summary>
    private bool Miscellaneous()
    {
        if (Accept("<!--"))
        {
            int end = _s.IndexOf("--", _p, StringComparison.Ordinal);
            if (end < 0)
            {
                _p = _s.Length;
                throw Error("Comment not terminated");
            }
            _p = end + 2;
            if (!Accept(">")) throw Error("Double hyphen within comment");
            return true;
        }
        if (!Accept("<?")) return false;
        if (Name() is not { } name) throw Error("xmlParsePI : no target name");
        if (name == "xml") throw Error("XML declaration allowed only at the start of the document");
        if (!At("?>") && !Blank(Current)) throw Error($"ParsePI: PI {name} space expected");
        int close = _s.IndexOf("?>", _p, StringComparison.Ordinal);
        if (close < 0)
        {
            _p = _s.Length;
            throw Error($"ParsePI: PI {name} never end ...");
        }
        _p = close + 2;
        return true;
    }

    private void Declaration()
    {
        _p += 5;
        SkipBlanks();
        if (Pseudo("version") is null) throw Error("Malformed declaration expecting version");
        bool blank = SkipBlanks();
        if (At("encoding"))
        {
            if (!blank) throw Error("Blank needed here");
            if (Pseudo("encoding") is not { } name) throw Error("Invalid XML encoding name");
            _encoding = name.ToUpperInvariant() switch
            {
                "UTF-8" or "UTF8" => Encoding.UTF8,
                "ISO-8859-1" or "ISO-LATIN-1" or "ISO LATIN 1" or "LATIN1" => Encoding.Latin1,
                "UTF-16" or "UTF16" => throw Error("Document labelled UTF-16 but has UTF-8 content"),
                _ => Find(name) ?? throw Error($"Unsupported encoding {name}"),
            };
            blank = SkipBlanks();
        }
        if (At("standalone"))
        {
            if (!blank) throw Error("Blank needed here");
            if (Pseudo("standalone") is not ("yes" or "no")) throw Error("standalone accepts only 'yes' or 'no'");
            SkipBlanks();
        }
        if (!Accept("?>")) throw Error("parsing XML declaration: '?>' expected");

        static Encoding? Find(string name)
        {
            try
            {
                Encoding found = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
                return found.IsSingleByte ? found : null;
            }
            catch (ArgumentException) { return null; }
        }
    }

    private string? Pseudo(string name)
    {
        if (!Accept(name)) return null;
        SkipBlanks();
        if (!Accept("=")) return null;
        SkipBlanks();
        return Quoted();
    }

    private string? Quoted()
    {
        if (Current is not ('"' or '\'')) return null;
        int close = _s.IndexOf(_s[_p], _p + 1);
        if (close < 0) return null;
        string text = _s[(_p + 1)..close];
        _p = close + 1;
        return text;
    }

    private void DocumentType()
    {
        SkipBlanks();
        if (Name() is null) throw Error("xmlParseDocTypeDecl : no DOCTYPE name !");
        SkipBlanks();
        ExternalId();
        SkipBlanks();
        if (Accept("["))
        {
            const string Rejected = "internal error: xmlParseInternalSubset: error detected in Markup declaration\n";
            while (true)
            {
                SkipBlanks();
                if (Accept("]")) break;
                if (_p >= _s.Length || Miscellaneous())
                {
                    if (_p >= _s.Length) throw Error("Extra content at the end of the document");
                    continue;
                }
                if (Accept("%"))
                {
                    // Parameter entities could only add declarations.
                    if (Name() is null || !Accept(";")) throw Error("PEReference: no name");
                    continue;
                }
                if (Accept("<!ENTITY")) EntityDeclaration();
                else if (Accept("<!ELEMENT") || Accept("<!ATTLIST") || Accept("<!NOTATION"))
                {
                    while (Current != '>')
                    {
                        if (_p >= _s.Length) throw Error(Rejected);
                        if (Quoted() is null) _p++;
                    }
                    _p++;
                }
                else throw Error(Rejected);
            }
            SkipBlanks();
        }
        if (!Accept(">")) throw Error("DOCTYPE improperly terminated");
    }

    private bool ExternalId()
    {
        if (Accept("SYSTEM"))
        {
            if (!SkipBlanks()) throw Error("Space required after 'SYSTEM'");
            if (Quoted() is null) throw Error("SystemLiteral \" or ' expected");
            return true;
        }
        if (!Accept("PUBLIC")) return false;
        if (!SkipBlanks()) throw Error("Space required after 'PUBLIC'");
        if (Quoted() is null) throw Error("PubidLiteral \" or ' expected");
        if (!SkipBlanks()) throw Error("Space required after the Public Identifier");
        if (Quoted() is null) throw Error("SystemLiteral \" or ' expected");
        return true;
    }

    private void EntityDeclaration()
    {
        if (!SkipBlanks()) throw Error("Space required after '<!ENTITY'");
        bool parameter = Accept("%");
        if (parameter && !SkipBlanks()) throw Error("Space required after '%'");
        if (Name() is not { } name) throw Error("xmlParseEntityDecl: no name");
        if (!SkipBlanks()) throw Error("Space required after the entity name");
        string? value = null;
        if (Current is '"' or '\'') value = EntityValue(Quoted() ?? throw Error("EntityValue: \" or ' expected"));
        else if (!ExternalId()) throw Error("Value required");
        else if (SkipBlanks() && Accept("NDATA"))
        {
            SkipBlanks();
            if (Name() is null) throw Error("NDATA declaration expects a name");
        }
        SkipBlanks();
        if (!Accept(">")) throw Error($"xmlParseEntityDecl: entity {name} not terminated");
        // The first declaration counts.
        if (!parameter) _entities.TryAdd(name, value);
    }

    /// <summary>Character references are replaced at once, entities when they are used.</summary>
    private string EntityValue(string raw)
    {
        if (raw.AsSpan().IndexOfAny('&', '%') < 0) return raw;
        StringBuilder b = new(raw.Length);
        for (int i = 0; i < raw.Length;)
            if (raw[i] == '&' && i + 1 < raw.Length && raw[i + 1] == '#') b.Append(CharacterReference(raw, ref i));
            else if (raw[i] is '&' or '%')
            {
                (string s, int p) = (_s, _p);
                (_s, _p) = (raw, i + 1);
                bool reference = Name() is not null && Current == ';';
                (_s, _p) = (s, p);
                if (!reference) throw Error($"EntityValue: '{raw[i]}' forbidden except for entities references");
                if (raw[i] == '%') throw Error("PEReferences forbidden in internal subset");
                b.Append(raw[i++]);
            }
            else b.Append(raw[i++]);
        return b.ToString();
    }

    /// <summary>Elements and text until the open element is closed, or to the end of an entity.</summary>
    private void Content()
    {
        int outside = _depth > 0 ? _open.Count : 0;
        while (_open.Count > outside || _depth > 0)
        {
            Check();
            if (_p >= _s.Length)
            {
                if (_depth > 0)
                {
                    if (_open.Count > outside) throw Error($"Premature end of data in tag {_open.Peek()} line 1");
                    return;
                }
                throw Error("Extra content at the end of the document");
            }
            if (_s[_p] == '&') Reference();
            else if (_s[_p] != '<') Characters();
            else if (At("</"))
            {
                if (_open.Count == outside) throw Error("chunk is not well balanced");
                if (_limited && _s.IndexOf('>', _p) < 0) throw new DoneException();
                _p += 2;
                string? name = Name();
                SkipBlanks();
                if (!Accept(">")) throw Error("expected '>'");
                string expected = _open.Pop();
                if (name != expected) throw Error($"Opening and ending tag mismatch: {expected} line 0 and {name ?? "unparsable"}");
                _sink.End(name);
            }
            else if (Accept("<![CDATA["))
            {
                int end = _s.IndexOf("]]>", _p, StringComparison.Ordinal);
                if (end < 0)
                {
                    _p = _s.Length;
                    throw Error("Extra content at the end of the document");
                }
                if (end > _p) _sink.Text(Decode(_s[_p..end]));
                _p = end + 3;
            }
            else if (Miscellaneous()) { }
            // Too short to tell what it is.
            else if (_depth == 0 && At("<!") && _s.Length - _p < 9) throw Error("Extra content at the end of the document");
            else Element();
        }
        Check();
    }

    private void Element()
    {
        _p++;
        if (Name() is not { } name) throw Error("xmlParseStartTag: invalid element name");
        List<(string Name, string Value)> attributes = [];
        HashSet<string> names = new(StringComparer.Ordinal);
        SkipBlanks();
        while (_p < _s.Length && Current != '>' && !At("/>"))
        {
            if (Name() is not { } key) throw Error("error parsing attribute name");
            SkipBlanks();
            if (!Accept("=")) throw Error($"Specification mandates value for attribute {key}");
            SkipBlanks();
            string value = AttributeValue();
            if (!names.Add(key)) throw Error($"Attribute {key} redefined");
            attributes.Add((Decode(key), value));
            if (Current == '>' || At("/>")) break;
            if (!SkipBlanks()) throw Error("attributes construct error");
        }
        bool empty = Accept("/>");
        if (!empty && !Accept(">")) throw Error($"Couldn't find end of Start Tag {name}{(_depth > 0 ? " line 1" : "")}");
        string decoded = Decode(name);
        _sink.Start(decoded, attributes);
        if (empty) _sink.End(decoded);
        else _open.Push(name);
    }

    private string AttributeValue()
    {
        char quote = Current;
        if (quote is not ('"' or '\'')) throw Error("AttValue: \" or ' expected");
        int end = _s.AsSpan(_p + 1).IndexOfAny(quote, '<');
        if (end < 0)
        {
            _p = _s.Length;
            throw Error("AttValue: ' expected");
        }
        end += ++_p;
        StringBuilder b = new(end - _p);
        AppendValue(b, _s[_p..end], 0);
        if (_s[end] == '<') throw Error("Unescaped '<' not allowed in attributes values");
        _p = end + 1;
        return Decode(b.ToString());
    }

    /// <summary>
    /// Unless entities are to be expanded (msl:substitute-entities), a reference to one of the document's own stays as it is, and
    /// an ampersand becomes "&amp;#38;".
    /// </summary>
    private void AppendValue(StringBuilder b, string raw, int depth)
    {
        for (int i = 0; i < raw.Length;)
        {
            char c = raw[i];
            if (c != '&')
            {
                if (c < 32 && !Blank(c)) throw Error("invalid character in attribute value");
                b.Append(Blank(c) ? ' ' : c);
                i++;
                continue;
            }
            if (i + 1 < raw.Length && raw[i + 1] == '#')
            {
                string text = CharacterReference(raw, ref i);
                b.Append(text == "&" && !_expandAttributes ? "&#38;" : text);
                continue;
            }
            string name = EntityName(raw, ref i);
            if (Predefined(name) is { } known)
            {
                b.Append(known == '&' && !_expandAttributes ? "&#38;" : known.ToString());
                continue;
            }
            if (Resolve(name) is not { } content) throw Error($"Attribute references external entity '{name}'");
            if (content.Contains('<')) throw Error($"'<' in entity '{name}' is not allowed in attributes values");
            Charge(content.Length, depth);
            if (_expandAttributes) AppendValue(b, content, depth + 1);
            else
            {
                AppendValue(new StringBuilder(), content, depth + 1);
                b.Append('&').Append(name).Append(';');
            }
        }
    }

    private void Charge(int length, int depth)
    {
        _expansion += Math.Min(length, MaxExpansion) + 64;
        if (depth >= MaxDepth || _expansion > MaxExpansion) throw Error("Detected an entity reference loop");
    }

    private string EntityName(string raw, ref int i)
    {
        (string whole, int at) = (_s, _p);
        (_s, _p) = (raw, i + 1);
        string? name = Name();
        bool closed = Current == ';';
        i = _p + 1;
        (_s, _p) = (whole, at);
        if (name is null) throw Error("xmlParseEntityRef: no name");
        if (!closed) throw Error("EntityRef: expecting ';'");
        return name;
    }

    private static char? Predefined(string name) => name switch { "lt" => '<', "gt" => '>', "amp" => '&', "quot" => '"', "apos" => '\'', _ => null };

    /// <summary>The text of an entity; null for one outside of the document.</summary>
    private string? Resolve(string name) => _entities.TryGetValue(name, out string? value) ? value : throw Error($"Entity '{name}' not defined");

    /// <summary>&amp;#N; or &amp;#xN; at i, in the encoding of the document.</summary>
    private string CharacterReference(string raw, ref int i)
    {
        bool hex = i + 2 < raw.Length && raw[i + 2] == 'x';
        long value = 0;
        for (i += hex ? 3 : 2; ; i++)
        {
            char c = i < raw.Length ? raw[i] : '\0';
            if (c == ';') break;
            if (hex ? !char.IsAsciiHexDigit(c) : !char.IsAsciiDigit(c)) throw Error($"CharRef: invalid {(hex ? "hexadecimal" : "decimal")} value");
            value = Math.Min(value * (hex ? 16 : 10) + Convert.ToInt32(c.ToString(), 16), 0x110000);
        }
        i++;
        if (value > 0x10FFFF) throw Error("xmlParseCharRef: character reference out of bounds");
        if (!Rune.IsValid((int)value) || value < 32 && value is not (9 or 10 or 13) || value is 0xFFFE or 0xFFFF) throw Error($"xmlParseCharRef: invalid xmlChar value {value}");
        // Kept as bytes like the rest of the text; a character that the encoding lacks cannot be.
        return Encoding.Latin1.GetString(_encoding.GetBytes(new Rune((int)value).ToString()));
    }

    private void Reference()
    {
        int at = _p;
        if (_p + 1 < _s.Length && _s[_p + 1] == '#')
        {
            string text = CharacterReference(_s, ref at);
            _p = at;
            _sink.Text(Decode(text));
            return;
        }
        string name = EntityName(_s, ref at);
        _p = at;
        if (Predefined(name) is { } known)
        {
            _sink.Text(known.ToString());
            return;
        }
        // What lies outside of the document is passed over in silence.
        if (Resolve(name) is not { } content) return;
        Charge(content.Length, _depth);
        (string whole, int next) = (_s, _p);
        (_s, _p) = (content, 0);
        _depth++;
        Content();
        _depth--;
        (_s, _p) = (whole, next);
    }

    private void Characters()
    {
        int length = _s.AsSpan(_p).IndexOfAny('<', '&');
        // An unfinished piece of text waits for more.
        if (length < 0 && _limited) throw new DoneException();
        int end = length < 0 ? _s.Length : _p + length;
        int bracket = _s.IndexOf("]]>", _p, end - _p, StringComparison.Ordinal);
        for (int i = _p; i < (bracket < 0 ? end : bracket); i++)
            if (_s[i] < 32 && !Blank(_s[i])) throw Error($"PCDATA invalid Char value {(int)_s[i]}");
        if (bracket >= 0) throw Error("Sequence ']]>' not allowed in content");
        string text = Decode(_s[_p..end]);
        _p = end;
        _sink.Text(text);
    }

    private string Decode(string raw)
    {
        if (!raw.AsSpan().ContainsAnyExceptInRange('\0', '\x7F')) return raw;
        byte[] bytes = Encoding.Latin1.GetBytes(raw);
        if (_encoding != Encoding.UTF8) return _encoding.GetString(bytes);
        ReadOnlySpan<byte> rest = bytes;
        int at = 0;
        while (Rune.DecodeFromUtf8(rest[at..], out _, out int n) == System.Buffers.OperationStatus.Done) at += n;
        if (at == rest.Length) return Encoding.UTF8.GetString(bytes);
        // The bytes shown are those of the document, not only of this piece of it.
        int place = _s.IndexOf(raw, StringComparison.Ordinal) is >= 0 and int found ? found + at : -1;
        StringBuilder b = new("Input is not proper UTF-8, indicate encoding !\nBytes:");
        for (int i = 0; i < 4; i++) b.Append($" 0x{(place < 0 ? (at + i < bytes.Length ? bytes[at + i] : 0) : place + i < _s.Length ? _s[place + i] : 0):X2}");
        throw Error(b.ToString());
    }
}
