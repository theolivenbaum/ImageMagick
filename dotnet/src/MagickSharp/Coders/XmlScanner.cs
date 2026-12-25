using System.Text;

namespace MagickSharp.Coders;

/// <summary>Receives a document as it is scanned.</summary>
internal interface IXmlSink
{
    /// <summary>Called first, with the encoding that the document declares, if any.</summary>
    void Declared(string? encoding);
    void Start(string name, List<(string Name, string Value)> attributes);
    void End(string name);
    void Text(string text);
    void Comment(string text);
}

/// <summary>
/// A small XML scanner for untrusted files. It reports names with their prefix, as SAX does. A document type is skipped: nothing
/// in it is read, no entity but the five of XML itself is ever expanded, and nothing is fetched. References to other entities
/// are dropped when there is a document type, and an error otherwise.
/// </summary>
internal ref struct XmlScanner
{
    private const int MaxDepth = 256, MaxText = 10_000_000, MaxAttributes = 10_000, MaxLength = 1 << 26;

    private readonly ReadOnlySpan<char> _s;
    private readonly IXmlSink _sink;
    private int _p;
    private bool _hasType;

    private XmlScanner(ReadOnlySpan<char> text, IXmlSink sink)
    {
        _s = text;
        _sink = sink;
    }

    public static void Parse(ReadOnlySpan<byte> data, IXmlSink sink)
    {
        if (data.Length > MaxLength) throw new MagickException("XML document too large");
        string text = Decode(data, out string? encoding);
        sink.Declared(encoding);
        new XmlScanner(text, sink).Document();
    }

    private static MagickException Error(string what) => new($"malformed XML: {what}");

    private static string Decode(ReadOnlySpan<byte> data, out string? declared)
    {
        Encoding encoding = Encoding.UTF8;
        bool marked = true;
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) data = data[3..];
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) encoding = Encoding.Unicode;
        else if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) encoding = Encoding.BigEndianUnicode;
        else if (data.StartsWith((ReadOnlySpan<byte>)[(byte)'<', 0])) encoding = Encoding.Unicode;
        else if (data.StartsWith((ReadOnlySpan<byte>)[0, (byte)'<'])) encoding = Encoding.BigEndianUnicode;
        else marked = false;
        if (marked && data[0] >= 0xFE) data = data[2..];
        declared = Declaration(encoding.GetString(data[..Math.Min(data.Length, 512)]), "encoding");
        if (!marked && declared is not null && !declared.Equals("UTF-8", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                encoding = CodePagesEncodingProvider.Instance.GetEncoding(declared) ?? Encoding.GetEncoding(declared);
            }
            catch (ArgumentException)
            {
                throw Error($"unknown encoding `{declared}'");
            }
        }
        else if (!marked && !System.Text.Unicode.Utf8.IsValid(data)) throw Error("invalid UTF-8");
        return encoding.GetString(data).Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static string? Declaration(string text, string name)
    {
        if (!text.StartsWith("<?xml ") && !text.StartsWith("<?xml\n") && !text.StartsWith("<?xml\t")) return null;
        int end = text.IndexOf("?>", StringComparison.Ordinal), at = text.IndexOf(name, StringComparison.Ordinal);
        if (end < 0 || at < 0 || at > end) return null;
        int quote = text.AsSpan(at, end - at).IndexOfAny('"', '\'');
        if (quote < 0) return null;
        quote += at;
        int close = text.IndexOf(text[quote], quote + 1);
        return close < 0 || close > end ? null : text[(quote + 1)..close];
    }

    private static bool Blank(char c) => c is ' ' or '\t' or '\n' or '\r';
    private readonly char Current => _p < _s.Length ? _s[_p] : '\0';

    private void SkipBlanks()
    {
        while (_p < _s.Length && Blank(_s[_p])) _p++;
    }

    private bool Accept(string token)
    {
        if (!_s[_p..].StartsWith(token)) return false;
        _p += token.Length;
        return true;
    }

    private ReadOnlySpan<char> Until(string end)
    {
        int length = _s[_p..].IndexOf(end);
        if (length < 0) throw Error($"`{end}' expected");
        ReadOnlySpan<char> found = _s.Slice(_p, length);
        _p += length + end.Length;
        return found;
    }

    private string Name()
    {
        int start = _p;
        while (_p < _s.Length && (char.IsLetterOrDigit(_s[_p]) || _s[_p] is '_' or ':' or '-' or '.' || _s[_p] >= 0x80)) _p++;
        if (_p == start || char.IsAsciiDigit(_s[start]) || _s[start] is '-' or '.' || _p - start > 50_000) throw Error("name expected");
        return _s[start.._p].ToString();
    }

    private void Document()
    {
        if (Accept("<?xml")) Until("?>");
        Stack<string> open = [];
        bool root = false;
        while (_p < _s.Length)
        {
            if (_s[_p] != '<')
            {
                if (open.Count > 0) Characters();
                else
                {
                    SkipBlanks();
                    if (_p < _s.Length && _s[_p] != '<') throw Error("text outside of the document element");
                }
                continue;
            }
            if (Accept("<!--"))
            {
                ReadOnlySpan<char> text = Until("--");
                if (!Accept(">")) throw Error("`--' within a comment");
                _sink.Comment(text.ToString());
            }
            else if (Accept("<![CDATA["))
            {
                if (open.Count == 0) throw Error("text outside of the document element");
                _sink.Text(Until("]]>").ToString());
            }
            else if (Accept("<?")) Until("?>");
            else if (Accept("<!DOCTYPE"))
            {
                if (root) throw Error("misplaced document type");
                DocumentType();
            }
            else if (Accept("</"))
            {
                string name = Name();
                SkipBlanks();
                if (!Accept(">") || !open.TryPop(out string? expected) || expected != name) throw Error($"mismatched end of `{name}'");
                _sink.End(name);
            }
            else
            {
                _p++;
                if (root && open.Count == 0) throw Error("more than one document element");
                root = true;
                string name = Name();
                List<(string, string)> attributes = Attributes();
                bool empty = Accept("/>");
                if (!empty && !Accept(">")) throw Error($"malformed start of `{name}'");
                if (open.Count >= MaxDepth) throw Error("elements nested too deeply");
                _sink.Start(name, attributes);
                if (empty) _sink.End(name);
                else open.Push(name);
            }
        }
        if (!root || open.Count > 0) throw Error("document ends too early");
    }

    /// <summary>Skips to the end of the declaration, over quoted strings, comments and the internal subset.</summary>
    private void DocumentType()
    {
        _hasType = true;
        for (int depth = 0; _p < _s.Length;)
        {
            char c = _s[_p++];
            switch (c)
            {
                case '"' or '\'':
                    int close = _s[_p..].IndexOf(c);
                    if (close < 0) throw Error("unterminated document type");
                    _p += close + 1;
                    break;
                case '<' when _s[_p..].StartsWith("!--"): Until("-->"); break;
                case '<' when _s[_p..].StartsWith("?"): Until("?>"); break;
                case '[' or '<': depth++; break;
                case ']': depth--; break;
                case '>':
                    if (depth == 0) return;
                    depth--;
                    break;
            }
        }
        throw Error("unterminated document type");
    }

    private List<(string Name, string Value)> Attributes()
    {
        List<(string Name, string Value)> list = [];
        while (true)
        {
            int before = _p;
            SkipBlanks();
            if (Current is '>' or '/' or '\0') return list;
            if (_p == before) throw Error("blank expected before an attribute");
            string name = Name();
            SkipBlanks();
            if (!Accept("=")) throw Error($"attribute `{name}' without a value");
            SkipBlanks();
            char quote = Current;
            if (quote is not ('"' or '\'')) throw Error("attribute value without quotes");
            _p++;
            int length = _s[_p..].IndexOf(quote);
            if (length < 0) throw Error("unterminated attribute value");
            ReadOnlySpan<char> raw = _s.Slice(_p, length);
            _p += length + 1;
            if (length > MaxText || raw.Contains('<')) throw Error("bad attribute value");
            foreach ((string other, _) in list) if (other == name) throw Error($"attribute `{name}' given twice");
            if (list.Count >= MaxAttributes) throw Error("too many attributes");
            list.Add((name, Expand(raw, attribute: true)));
        }
    }

    private void Characters()
    {
        int length = _s[_p..].IndexOf('<');
        if (length < 0) length = _s.Length - _p;
        if (length > MaxText) throw Error("text too long");
        ReadOnlySpan<char> raw = _s.Slice(_p, length);
        _p += length;
        if (raw.IndexOf("]]>") >= 0) throw Error("`]]>' in text");
        // A reference ends one piece of text and is a piece of its own.
        while (!raw.IsEmpty)
        {
            int and = raw.IndexOf('&');
            int take = and < 0 ? raw.Length : and > 0 ? and : raw.IndexOf(';') + 1;
            if (take == 0) throw Error("unterminated reference");
            string text = Expand(raw[..take], attribute: false);
            if (text.Length > 0) _sink.Text(text);
            raw = raw[take..];
        }
    }

    private readonly string Expand(ReadOnlySpan<char> raw, bool attribute)
    {
        if (!raw.ContainsAny('&', '\n', '\t')) return raw.ToString();
        StringBuilder b = new(raw.Length);
        while (!raw.IsEmpty)
        {
            char c = raw[0];
            if (c != '&')
            {
                b.Append(attribute && Blank(c) ? ' ' : c);
                raw = raw[1..];
                continue;
            }
            int end = raw.IndexOf(';');
            if (end < 2) throw Error("unterminated reference");
            ReadOnlySpan<char> name = raw[1..end];
            raw = raw[(end + 1)..];
            if (name[0] == '#')
            {
                bool hex = name.Length > 1 && name[1] == 'x';
                if (!int.TryParse(name[(hex ? 2 : 1)..], hex ? System.Globalization.NumberStyles.AllowHexSpecifier : System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int code) || !Rune.IsValid(code) || code < 32 && code is not (9 or 10 or 13))
                    throw Error("invalid character reference");
                b.Append(new Rune(code).ToString());
                continue;
            }
            switch (name)
            {
                case "lt": b.Append('<'); break;
                case "gt": b.Append('>'); break;
                case "amp": b.Append('&'); break;
                case "quot": b.Append('"'); break;
                case "apos": b.Append('\''); break;
                default:
                    if (!_hasType) throw Error($"entity `{name.ToString()}' not defined");
                    break;
            }
        }
        return b.ToString();
    }
}
