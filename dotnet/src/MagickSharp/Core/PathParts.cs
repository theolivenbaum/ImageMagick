namespace MagickSharp;

/// <summary>
/// GetPathComponent(): splits "FORMAT:folder/name.ext[modifier]". The modifier is a scene list or a geometry; text in
/// brackets that is neither belongs to the name.
/// </summary>
internal readonly struct PathParts
{
    /// <summary>The format prefix without its colon, or "".</summary>
    public string Magick { get; }
    /// <summary>The path without prefix and modifier.</summary>
    public string Canonical { get; }
    /// <summary>The text between the brackets, or "".</summary>
    public string Modifier { get; }
    private readonly int _name;

    public PathParts(string path)
    {
        Modifier = Magick = "";
        if (path.Length > 2 && path[^1] == ']' && path.LastIndexOf('[') is >= 0 and int open)
        {
            string inside = path[(open + 1)..^1];
            if (IsSceneList(inside) || Geometry.Parse(inside, out _) != 0) (Modifier, path) = (inside, path[..open]);
        }
        for (int p = 0; p < path.Length; p++)
        {
            if (path[p] == '%' && p + 1 < path.Length && path[p + 1] == '[')
            {
                p = path.IndexOf(']', p);
                if (p < 0) break;
            }
            if (p == 0 || path[p] != ':' || Path.Exists(path)) continue;
            (Magick, path) = (path[..p], path[(p + 1)..]);
            break;
        }
        Canonical = path;
        // As in the original, a separator that starts the path counts for the name but not for the folder.
        _name = path.LastIndexOf('/') + 1;
    }

    public string Folder => Canonical[..Math.Max(_name - 1, 0)];
    public string Name => Canonical[_name..];
    public string Extension => Name.LastIndexOf('.') is > 0 and int dot ? Name[(dot + 1)..] : "";
    public string BaseName => Name.LastIndexOf('.') is > 0 and int dot ? Name[..dot] : Name;
    /// <summary>The path without its extension.</summary>
    public string Root => Canonical[..(_name + BaseName.Length)];

    /// <summary>IsSceneGeometry(): "3", "0-2,-1".</summary>
    public static bool IsSceneList(string text)
    {
        if (text.AsSpan().ContainsAnyExcept("0123456789-, ")) return false;
        int p = 0;
        Geometry.ReadDouble(text.AsSpan().TrimStart(), ref p);
        return p > 0;
    }

    /// <summary>The smallest range with all numbers of a selection, or null when it counts from the end.</summary>
    internal static (int First, int Count)? SceneRange(string text)
    {
        int low = int.MaxValue, high = 0;
        foreach (Range r in text.AsSpan().Split(','))
        {
            ReadOnlySpan<char> part = text.AsSpan(r).Trim();
            int dash = part.IndexOf('-');
            if (dash == 0 || !int.TryParse(dash < 0 ? part : part[..dash], out int first)) return null;
            int last = first;
            if (dash > 0 && !int.TryParse(part[(dash + 1)..], out last) || last < 0) return null;
            low = Math.Min(low, Math.Min(first, last));
            high = Math.Max(high, Math.Max(first, last));
        }
        return low == int.MaxValue ? null : (low, (int)Math.Min((long)high - low + 1, int.MaxValue));
    }

    /// <summary>The positions that a scene list selects from a list of <paramref name="count"/> images (CloneImages).</summary>
    /// <param name="missing">Is told the numbers that select nothing.</param>
    public static IEnumerable<int> Scenes(string text, int count, int step = 1, Action<int>? missing = null)
    {
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-', 1);
            if (!int.TryParse(dash < 0 ? part : part.AsSpan(0, dash), out int first)) yield break;
            int last = first, wanted = first;
            bool found = false;
            if (dash >= 0 && !int.TryParse(part.AsSpan(dash + 1), out last)) yield break;
            first = Position(first);
            last = Position(last);
            for (int k = first; first <= last ? k <= last : k >= last; k += first <= last ? step : -step)
            {
                if ((uint)k < count) { found = true; yield return k; }
                if (!found) missing?.Invoke(wanted);
            }
        }

        int Position(int k) => k < 0 ? (int)Math.Max(k + (long)count, int.MinValue) : Math.Min(k, count);
    }
}
