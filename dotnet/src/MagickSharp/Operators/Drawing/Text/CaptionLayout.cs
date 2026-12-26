using System.Text;

namespace MagickSharp.Operators.Drawing;

/// <summary>Port of FormatMagickCaption() (annotate.c): breaks text into lines of a given width.</summary>
internal static class CaptionLayout
{
    /// <summary>The text with line feeds where lines end. <paramref name="metrics"/> are those of the last measured line.</summary>
    /// <param name="split">Whether to break words that are wider than a line.</param>
    public static string Break(string text, DrawInfo info, int columns, bool split, out TextMetrics metrics, out int lineFeeds)
    {
        List<Rune> caption = [.. text.EnumerateRunes()];
        DrawInfo measure = info.Clone();
        StringBuilder line = new();
        measure.Text = "";
        metrics = AnnotatePainter.Measure(measure);
        bool splitWord = false;
        int space = -1, lineStart = 0, width = 0;
        for (int p = 0; p < caption.Count; p++)
        {
            int code = caption[p].Value;
            if (code == '\n')
            {
                line.Clear();
                (space, splitWord, width) = (-1, false, 0);
                continue;
            }
            if (IsSpace(code) && code != 0xa0)
            {
                if (width > columns) caption[p] = new('\n');
                (space, splitWord) = (p, false);
            }
            if (line.Length == 0) lineStart = p;
            line.Append(caption[p]);
            // Lines break at spaces, so whole words are measured, but single characters where a word must be split and in
            // scripts whose letters can get narrower when joined to the next one.
            int next = p + 1 < caption.Count ? caption[p + 1].Value : 0;
            if (!splitWord && info.Kerning >= 0.0 && next is > 0x20 and < 0x590 && !IsSpace(next)) continue;
            width = Measure(ref metrics);
            if (width <= columns) continue;
            if (space < 0 && !splitWord)
            {
                splitWord = true;
                p = lineStart;
                line.Clear().Append(caption[p]);
                width = Measure(ref metrics);
                if (width <= columns) continue;
            }
            if (space >= 0)
            {
                p = space;
                caption[p] = new('\n');
            }
            else if ((split || caption[p].Utf8SequenceLength > 2) && p > 0 && caption[p - 1].Value != '\n') caption.Insert(p, new('\n'));
            line.Clear();
            space = -1;
        }
        StringBuilder result = new(caption.Count);
        lineFeeds = 0;
        foreach (Rune r in caption)
        {
            result.Append(r);
            if (r.Value == '\n') lineFeeds++;
        }
        return result.ToString();

        int Measure(ref TextMetrics metrics)
        {
            measure.Text = line.ToString();
            metrics = AnnotatePainter.Measure(measure);
            return (int)Math.Clamp(metrics.Width + info.StrokeWidth + 0.5, 0, int.MaxValue);
        }
    }

    /// <summary>IsUTFSpace()</summary>
    private static bool IsSpace(int code) => code is >= 0x9 and <= 0xd or 0x20 or 0x85 or 0xa0 or 0x1680 or 0x180e
        or >= 0x2000 and <= 0x200a or 0x2028 or 0x2029 or 0x202f or 0x205f or 0x3000;
}
