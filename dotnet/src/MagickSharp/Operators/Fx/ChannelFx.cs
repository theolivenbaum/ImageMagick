using System.Globalization;

namespace MagickSharp.Operators;

internal static partial class BuiltinOperators
{
    private static void RegisterFx(OperatorTable table)
    {
        table.List("-fx", 1, static (context, a) =>
            context.ReplaceImages([new FxExpression(context.Images, 0, a[0], a.Settings).Apply()]));
        // Every image, each replaced before the next one is worked out.
        table.List("+fx", 1, static (context, a) =>
        {
            for (int i = 0; i < context.Images.Count; i++) context.Images[i].ReplacePixels(new FxExpression(context.Images, i, a[0], a.Settings).Apply());
        });
        table.List("-channel-fx", 1, static (context, a) => context.ReplaceImages(ChannelFx.Apply(context.Images, a[0])));
    }
}

/// <summary>
/// ChannelFxImage() of MagickCore/channel.c: copies, exchanges, transfers or sets channels, for example "red&lt;=&gt;blue",
/// "green=50%" or "red | green". ';' starts another output image and '|' moves on to the next input image.
/// </summary>
internal static class ChannelFx
{
    private enum Operation { Extract, Assign, Exchange, Transfer }

    public static List<Image> Apply(IReadOnlyList<Image> images, string expression)
    {
        int position = 0, sourceIndex = 0, copied = 0, target = 0;
        Operation operation = Operation.Extract;
        float level = 0f;
        Image source = images[0];
        List<Image> results = [source.Clone()];
        string token = Next(expression, ref position);
        while (token.Length > 0)
        {
            switch (token[0])
            {
                case ',': token = Next(expression, ref position); break;
                case '|':
                    if (sourceIndex + 1 < images.Count) source = images[++sourceIndex];
                    token = Next(expression, ref position);
                    break;
                case ';':
                    if (operation == Operation.Extract && copied == 1) ColorspaceTransform.Assign(results[^1], Colorspace.Gray);
                    token = Next(expression, ref position);
                    if (token.Length == 0) return results;
                    results.Add(source.Clone());
                    copied = target = 0;
                    break;
            }
            if (token.Length == 0) break;
            Image result = results[^1];
            int from = Channel(token);
            if (!Exists(source, from)) throw new MagickException($"-channel-fx: the image has no channel '{token}'");
            operation = Operation.Extract;
            token = Next(expression, ref position);
            if (token == "<")
            {
                operation = Operation.Exchange;
                token = Next(expression, ref position);
            }
            if (token == "=")
            {
                if (operation != Operation.Exchange) operation = Operation.Assign;
                token = Next(expression, ref position);
            }
            if (token == ">")
            {
                if (operation != Operation.Exchange) operation = Operation.Transfer;
                token = Next(expression, ref position);
            }
            if (operation != Operation.Extract)
            {
                target = from;
                if (operation == Operation.Assign) level = Quantum.FromDouble(OptionParser.NumberOrPercent(token, Quantum.Range + 1.0));
                else
                {
                    target = Channel(token);
                    if (target == FxAlpha && !result.HasAlpha) result.AddAlpha();
                    if (target == FxAlpha) result.Attributes.AlphaTrait = AlphaTrait.Blend;
                }
                token = Next(expression, ref position);
            }
            if (operation == Operation.Assign) Fill(result, target, source, level);
            else Copy(source, from, result, target);
            copied++;
            if (operation == Operation.Exchange)
            {
                Copy(source, target, result, from);
                copied++;
            }
            if (operation == Operation.Extract) target++;
        }
        if (operation == Operation.Extract && copied == 1) ColorspaceTransform.Assign(results[^1], Colorspace.Gray);
        return results;
    }

    private const int FxAlpha = Fx.FxChannel.Alpha;

    /// <summary>GetNextToken() for this syntax: a name, a number with optional %, or one character.</summary>
    private static string Next(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        int start = position;
        if (start >= text.Length) return "";
        ReadOnlySpan<char> rest = text.AsSpan(start);
        int length = 0;
        if (char.IsAsciiLetter(rest[0]))
                    {
            length = rest.IndexOfAny(" \t\r\n=,:;<>");
            if (length < 0) length = rest.Length;
        }
        else
        {
            Geometry.ReadDouble(rest, ref length);
            if (length > 0 && length < rest.Length && rest[length] == '%') length++;
        }
        position += Math.Max(length, 1);
        return text[start..position];
    }

    /// <summary>ParsePixelChannelOption(), without index, mask and meta channels.</summary>
    private static int Channel(string name)
    {
        // As in the original, names joined without blanks are combined bit by bit.
        if (name.Length > 1 && name.Contains('|')) return name.Split('|').Aggregate(0, static (bits, part) => bits | Channel(part));
        switch (name.ToLowerInvariant())
        {
            case "r" or "red" or "c" or "cyan" or "gray" or "undefined" or ";" or "|": return 0;
            case "g" or "green" or "m" or "magenta" or "cb": return 1;
            case "b" or "blue" or "y" or "yellow" or "cr": return 2;
            case "k" or "bk" or "black": return 3;
            case "a" or "alpha" or "o": return FxAlpha;
        }
        return int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= FxAlpha ? n
            : throw new MagickException($"unrecognized channel type `{name}'");
    }

    private static bool Exists(Image image, int channel) => channel switch
    {
        FxAlpha => image.HasAlpha,
        3 => image.ColorChannels == 4,
        _ => channel < 3,
    };

    private static void Copy(Image source, int from, Image target, int to)
    {
        if (!Exists(target, to) || !Exists(source, from)) return;
        int i = FxExpression.Offset(source, from), o = FxExpression.Offset(target, to), n = source.Channels, m = target.Channels;
        int width = Math.Min(source.Width, target.Width), height = Math.Min(source.Height, target.Height);
        _ = target.MutablePixels;
        RowParallel.For(height, width * 2L, y =>
        {
            ReadOnlySpan<float> s = source.Row(y);
            Span<float> d = target.MutableRow(y)[..(width * m)];
            for (int x = o, p = i; x < d.Length && p < s.Length; x += m, p += n) d[x] = s[p];
        });
        target.Synchronize();
    }

    private static void Fill(Image target, int channel, Image source, float level)
    {
        if (!Exists(target, channel)) return;
        int o = FxExpression.Offset(target, channel), m = target.Channels, width = Math.Min(source.Width, target.Width);
        _ = target.MutablePixels;
        RowParallel.For(Math.Min(source.Height, target.Height), width, y =>
        {
            Span<float> d = target.MutableRow(y)[..(width * m)];
            for (int x = o; x < d.Length; x += m) d[x] = level;
        });
        target.Synchronize();
    }
}
