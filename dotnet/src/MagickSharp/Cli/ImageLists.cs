using System.Globalization;
using MagickSharp.Operators;

namespace MagickSharp;

/// <summary>Operations on the order and number of images (MagickCore/list.c).</summary>
internal static class ImageLists
{
    /// <summary>CloneImages(): copies of the images that a selection like "0,2--1" names, in its order.</summary>
    public static List<Image> Clone(IReadOnlyList<Image> images, string scenes, Session session)
    {
        List<Image> result = [];
        int length = images.Count, p = 0;
        if (length == 0) return result;
        long limit = 2L * length;
        long step = 1;
        if (images[0].Attributes.Artifacts.TryGetValue("frames:step", out string? text))
        {
            step = Math.Abs(Math.Clamp((long)OptionParser.Number(text), -limit, limit));
            if (step == 0) step = 1;
        }
        while (Next(scenes, ref p, out long first))
        {
            long offset = first;
            first = Limit(first);
            long last = first;
            if (Follows(scenes, ref p) && !Next(scenes, ref p, out last)) break;
            last = Limit(last);
            long by = first > last ? -step : step;
            bool match = false, reported = false;
            for (; by > 0 ? first <= last : first >= last; first += by)
            {
                if (first >= 0 && first < length)
                {
                    result.Add(images[(int)first].Clone());
                    match = true;
                }
                if (match || reported) continue;
                session.Error($"invalid image index {CFormat.G(offset)} `{images[0].Attributes.FileName}'");
                reported = true;
            }
        }
        return result;

        long Limit(long index)
        {
            if (index < 0) index += length;
            else if (index > length) index = length;
            return index % limit;
        }
    }

    /// <summary>DeleteImages(): the places that a selection names.</summary>
    public static HashSet<int> Select(int length, string scenes)
    {
        HashSet<int> chosen = [];
        int p = 0;
        while (Next(scenes, ref p, out long first))
        {
            if (first < 0) first += length;
            long last = first;
            if (Follows(scenes, ref p))
            {
                if (!Next(scenes, ref p, out last)) break;
                if (last < 0) last += length;
            }
            if (first > last) continue;
            for (long i = Math.Max(first, 0); i <= Math.Min(last, length - 1); i++) chosen.Add((int)i);
        }
        return chosen;
    }

    /// <summary>GetImageFromList(): counts from the end when negative. Returns -1 for an image that is not there.</summary>
    public static int Find(int length, double index)
    {
        if (index < 0) index += length;
        return index >= 0 && index < length ? (int)index : -1;
    }

    /// <summary>ShuffleImages()</summary>
    public static void Shuffle(List<Image> images, string mode, FilterRandom random)
    {
        (Image Image, int Index)[] order = [.. images.Select(static (image, i) => (image, i))];
        switch (mode.ToLowerInvariant())
        {
            case "ascending": Array.Sort(order, static (a, b) => Compare(a, b, 1)); break;
            case "descending": Array.Sort(order, static (a, b) => Compare(a, b, -1)); break;
            case "random":
                for (int i = order.Length - 1; i > 0; i--)
                {
                    int j = Math.Min((int)(random.Next() * (i + 1.0)), i);
                    (order[i], order[j]) = (order[j], order[i]);
                }
                break;
        }
        for (int i = 0; i < order.Length; i++) images[i] = order[i].Image;

        static int Compare((Image Image, int Index) a, (Image Image, int Index) b, int sign)
        {
            int names = string.CompareOrdinal(a.Image.Attributes.FileName.ToLowerInvariant(), b.Image.Attributes.FileName.ToLowerInvariant());
            return names != 0 ? sign * names : a.Index.CompareTo(b.Index);
        }
    }

    private static bool Follows(string text, ref int p)
    {
        while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        if (p >= text.Length || text[p] != '-') return false;
        p++;
        return true;
    }

    /// <summary>strtol(), after blanks and commas.</summary>
    private static bool Next(string text, ref int p, out long value)
    {
        while (p < text.Length && (char.IsWhiteSpace(text[p]) || text[p] == ',')) p++;
        int start = p;
        if (p < text.Length && text[p] is '-' or '+') p++;
        while (p < text.Length && char.IsAsciiDigit(text[p])) p++;
        if (long.TryParse(text.AsSpan(start, p - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return true;
        value = p > start + 1 ? text[start] == '-' ? int.MinValue : int.MaxValue : 0;
        return p > start + 1;
    }
}
