using System.Globalization;
using System.Text;

namespace MagickSharp;

/// <summary>
/// NewXMLTree() of MagickCore/xml-tree.c: a forgiving parser that keeps what it understood before the first error.
/// Document types are skipped, so that no entities but the predefined ones and character references exist.
/// </summary>
internal sealed class XmlTree
{
    private const string Space = "\t\r\n ";
    private const int MaxDepth = 600;

    /// <summary>An element with its text, and its children in order.</summary>
    internal sealed class Node(string tag, Node? parent)
    {
        public string Tag { get; } = tag;
        public Node? Parent { get; } = parent;
        public StringBuilder Text { get; } = new();
        public List<Node> Children { get; } = [];
        public string Content => Text.ToString();

        /// <summary>GetXMLTreeChild(): the first child of this name.</summary>
        public Node? Child(string tag) => Children.Find(c => c.Tag == tag);
    }

    private readonly string _text;
    private Node? _root, _node;
    private bool _closed;
    private int _depth;

    private XmlTree(string text) => _text = text;

    /// <summary>What went wrong, as the original words it, or null.</summary>
    public string? Problem { get; private set; }

    public Node? Root => _root;

    public static XmlTree Parse(ReadOnlySpan<byte> data)
    {
        string text;
        if (data.Length > 1 && data[0] is 0xFE or 0xFF) text = (data[0] == 0xFE ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(data[2..]);
        else
        {
            int end = data.IndexOf((byte)0);
            text = Encoding.UTF8.GetString(end < 0 ? data : data[..end]);
        }
        XmlTree tree = new(text);
        string? problem = tree.Read();
        if (problem is not null) tree.Problem = "ParseError " + problem;
        return tree;
    }

    private string? Read()
    {
        int length = _text.Length;
        int p = _text.IndexOf('<');
        // The last character only counts as the end of a tag.
        if (length == 0 || p < 0 || p >= length - 1) return "root tag missing";
        bool closes = _text[^1] == '>';
        int end = length - 1, ignored = 0;
        for (p++; ; p++)
        {
            int tag = p;
            char c = At(p);
            if (char.IsAsciiLetter(c) || c is '_' or ':' || c >= 0x80)
            {
                if (_closed) return null;
                p = Skip(p, Space + "/>");
                string name = _text[tag..p];
                while (char.IsWhiteSpace(At(p))) p++;
                if ((char.IsAsciiLetter(At(p)) || At(p) == '_') && ignored == 0)
                {
                    while (At(p) is not ('\0' or '/' or '>'))
                    {
                        p = Skip(p, Space + "=/>");
                        if (At(p) == '=' || char.IsWhiteSpace(At(p)))
                        {
                            p++;
                            while (p < end && (Space.Contains(_text[p]) || _text[p] == '=')) p++;
                            c = At(p);
                            if (c is '"' or '\'')
                            {
                                p++;
                                while (p < end && _text[p] != c) p++;
                                if (p >= end) return $"missing {c}";
                                p++;
                            }
                        }
                        while (char.IsWhiteSpace(At(p))) p++;
                    }
                }
                else while (At(p) is not ('\0' or '/' or '>')) p++;
                if (At(p) == '/')
                {
                    p++;
                    if (p < end ? _text[p] != '>' : !closes)
                    {
                        if (!name.StartsWith("rdf:", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("x:xmpmeta", StringComparison.OrdinalIgnoreCase)) return "missing >";
                    }
                    if (ignored == 0 && !IsSkipped(name))
                    {
                        if (!Open(name)) return $"unexpected open tag </{name}>";
                        Close(name);
                    }
                }
                else if (At(p) == '>' || p >= end && closes)
                {
                    if (ignored == 0 && !IsSkipped(name))
                    {
                        if (!Open(name)) return $"unexpected open tag </{name}>";
                    }
                    else ignored++;
                }
                else return "missing >";
            }
            else if (c == '/')
            {
                p = Skip(tag + 1, Space + ">");
                if (p >= end && !closes) return "missing >";
                string name = _text[(tag + 1)..Math.Max(p, tag + 1)];
                if (ignored == 0 && !Close(name)) return $"unexpected closing tag </{name}>";
                if (ignored > 0) ignored--;
                while (p < end && Space.Contains(_text[p])) p++;
            }
            else if (Starts(p, "!--"))
            {
                p = Find(p + 3, "--");
                if (p < 0) return "unclosed <!--";
                p += 2;
                if (p < end ? _text[p] != '>' : !closes) return "unclosed <!--";
            }
            else if (Starts(p, "![CDATA["))
            {
                p = Find(p, "]]>");
                if (p < 0) return "unclosed <![CDATA[";
                p += 2;
                if (ignored == 0) Append(_text.AsSpan(tag + 8, p - tag - 10), references: false);
            }
            else if (Starts(p, "!DOCTYPE"))
            {
                bool inside = false;
                while (p < end && (inside ? _text[p] != ']' || !EndsAfter(p) : _text[p] != '>'))
                {
                    if (_text[p] == '[') inside = true;
                    p = Skip(p + 1, "[]>");
                }
                if (p >= end && !closes) return "unclosed <!DOCTYPE";
                if (inside) p++;
            }
            else if (c == '?')
            {
                do
                {
                    int next = p < end ? _text.IndexOf('?', p, end - p) : -1;
                    if (next < 0)
                    {
                        p = -1;
                        break;
                    }
                    p = next + 1;
                }
                while (p < end && _text[p] != '>');
                if (p < 0 || p >= end && !closes || p - tag < 2) return "unclosed <?";
            }
            else return "unexpected <";
            if (p >= end) break;
            p++;
            int start = p;
            if (At(p) != '\0' && At(p) != '<')
            {
                while (p < end && _text[p] != '<') p++;
                if (p >= end) break;
                if (ignored == 0) Append(_text.AsSpan(start, p - start), references: true);
            }
            else if (p >= end) break;
        }
        return _closed ? null : _node is null ? "root tag missing" : $"unclosed tag: '{_node.Tag}'";

        char At(int i) => i < end ? _text[i] : '\0';
        int Skip(int i, string stops)
        {
            while (i < end && !stops.Contains(_text[i])) i++;
            return Math.Min(i, Math.Max(end, 0));
        }
        bool Starts(int i, string what) => i + what.Length <= end && string.CompareOrdinal(_text, i, what, 0, what.Length) == 0;
        int Find(int i, string what) => i < end ? _text.IndexOf(what, i, end - i, StringComparison.Ordinal) : -1;
        bool EndsAfter(int i)
        {
            for (i++; i < end && Space.Contains(_text[i]); i++) { }
            return At(i) == '>';
        }
    }

    private static bool IsSkipped(string tag) => tag.Equals("rdf:Bag", StringComparison.OrdinalIgnoreCase) || tag.Equals("rdf:Seq", StringComparison.OrdinalIgnoreCase);

    private bool Open(string tag)
    {
        if (_depth >= MaxDepth) return false;
        Node node = new(tag, _node);
        if (_node is null) _root = node;
        else _node.Children.Add(node);
        _node = node;
        _depth++;
        return true;
    }

    private bool Close(string tag)
    {
        if (_closed || _node is null || _node.Tag != tag) return false;
        if (_node.Parent is null) _closed = true;
        _node = _node.Parent;
        _depth--;
        return true;
    }

    /// <summary>ParseEntities() for text.</summary>
    private void Append(ReadOnlySpan<char> text, bool references)
    {
        if (_node is null) return;
        StringBuilder to = _node.Text;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                to.Append('\n');
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                continue;
            }
            int semicolon = references && text[i] == '&' ? text[i..].IndexOf(';') : -1;
            if (semicolon < 2 || Reference(text.Slice(i + 1, semicolon - 1)) is not { } character)
            {
                to.Append(text[i]);
                continue;
            }
            to.Append(character);
            i += semicolon;
        }
    }

    private static string? Reference(ReadOnlySpan<char> name)
    {
        switch (name)
        {
            case "lt": return "<";
            case "gt": return ">";
            case "quot": return "\"";
            case "apos": return "'";
            case "amp": return "&";
        }
        if (name[0] != '#') return null;
        bool hex = name.Length > 1 && name[1] == 'x';
        return int.TryParse(name[(hex ? 2 : 1)..], hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out int code)
            && Rune.IsValid(code) && code > 0 ? new Rune(code).ToString() : null;
    }
}
