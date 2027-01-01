namespace MagickSharp;

/// <summary>Port of GlobExpression() and IsOptionMember(): patterns with *, ?, [a-z], {a,b} and backslashes.</summary>
internal static class Glob
{
    /// <summary>Whether an option is in a list separated by commas or spaces. "!name" ends the search for that name.</summary>
    internal static bool IsMember(string option, string list)
    {
        foreach (string item in list.Split([',', ' ', '\t', '\n', '\r', '`', ';', '&', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            string pattern = item.Replace("\"", "").Replace("'", "");
            if (pattern.StartsWith('!') && pattern.AsSpan(1).Equals(option, StringComparison.OrdinalIgnoreCase)) return false;
            if (Matches(option, pattern)) return true;
        }
        return false;
    }

    /// <summary>Whether a pattern describes the whole text, whatever the case of the letters. An empty one always does.</summary>
    internal static bool Matches(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
        // "name[0]" and "name[100x100]" select images rather than names.
        => pattern.IsEmpty || !(pattern.Contains('[') && pattern.IndexOfAny('{', '*', '?') < 0 && new PathParts(pattern.ToString()).Modifier != "") && Match(text, pattern, 0) == true;

    /// <summary>Null when no later start of the text can match either.</summary>
    private static bool? Match(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, int depth)
    {
        if (depth >= 1000) return null;
        while (!pattern.IsEmpty)
        {
            char p = pattern[0];
            if (text.IsEmpty && p is not ('*' or '{')) break;
            switch (p)
            {
                case '*':
                    pattern = pattern.TrimStart('*');
                    if (pattern.IsEmpty) return true;
                    for (; ; text = text[1..])
                    {
                        if (Match(text, pattern, depth + 1) is not false and var found) return found;
                        if (text.IsEmpty) return null;
                    }
                case '?':
                    break;
                case '[':
                {
                    int end = 1;
                    for (; end < pattern.Length && pattern[end] != ']'; end++) if (pattern[end] == '\\') end++;
                    if (end >= pattern.Length || !InSet(text[0], pattern[1..end])) return false;
                    pattern = pattern[end..];
                    break;
                }
                case '{':
                {
                    int end = 1;
                    for (; end < pattern.Length && pattern[end] != '}'; end++) if (pattern[end] == '\\') end++;
                    if (end >= pattern.Length) return false;
                    ReadOnlySpan<char> list = pattern[1..end], rest = pattern[(end + 1)..];
                    while (true)
                    {
                        int next = 0;
                        for (; next < list.Length && list[next] != ','; next++) if (list[next] == '\\') next++;
                        next = Math.Min(next, list.Length);
                        if (Match(text, string.Concat(list[..next], rest), depth + 1) == true) return true;
                        if (next >= list.Length) return false;
                        list = list[(next + 1)..];
                    }
                }
                default:
                    if (p == '\\')
                    {
                        pattern = pattern[1..];
                        if (pattern.IsEmpty) return false;
                    }
                    if (char.ToLowerInvariant(pattern[0]) != char.ToLowerInvariant(text[0])) return false;
                    break;
            }
            pattern = pattern[1..];
            text = text[1..];
        }
        return text.IsEmpty && pattern.TrimStart('*').IsEmpty;
    }

    private static bool InSet(char c, ReadOnlySpan<char> set)
    {
        char other = char.IsAsciiLetter(c) ? (char)(c ^ 32) : c;
        bool found = false;
        while (!set.IsEmpty)
        {
            char low = Take(ref set), high = low;
            // A hyphen at the end stands for itself.
            if (set.Length > 1 && set[0] == '-')
            {
                set = set[1..];
                high = Take(ref set);
            }
            found |= c >= low && c <= high || other >= low && other <= high;
        }
        return found;

        static char Take(ref ReadOnlySpan<char> set)
        {
            if (set[0] == '\\' && set.Length > 1) set = set[1..];
            char first = set[0];
            set = set[1..];
            return first;
        }
    }
}
