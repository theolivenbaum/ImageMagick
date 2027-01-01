using System.Runtime.InteropServices;
using System.Text;
using MagickSharp.Coders;
using MagickSharp.Operators;
using MagickSharp.Operators.Drawing;

namespace MagickSharp;

/// <summary>What the programs say about themselves: usage texts, the version, and the tables of -list.</summary>
internal static class Listings
{
    private const string Rule = "-------------------------------------------------------------------------------\n";

    /// <summary>ListMagickVersion()</summary>
    public static string Version => $"""
        Version: {PropertyText.Version}, {RuntimeInformation.ProcessArchitecture} https://imagemagick.org
        Copyright: (C) 1999 ImageMagick Studio LLC
        License: https://imagemagick.org/license/
        Features: HDRI
        Delegates (built-in): 
        Compiler: {RuntimeInformation.FrameworkDescription}

        """;

    /// <summary>The usage of a program with the version before it.</summary>
    public static string Usage(string program) => Version + Section("usage.txt", program);

    /// <summary>The name of a list as the original writes it, or null.</summary>
    public static string? FindList(string name)
    {
        if (name.StartsWith('-')) return null;
        string plain = Plain(name);
        return Section("lists.txt", "List").Split('\n').FirstOrDefault(l => l.Length > 0 && Plain(l).Equals(plain, StringComparison.OrdinalIgnoreCase));

        static string Plain(string text) => text.Replace("-", "").Replace("_", "");
    }

    /// <summary>One of the names of -list list.</summary>
    public static string List(string name) => name.ToLowerInvariant() switch
    {
        "font" => TypeCatalog.List(),
        "color" => Colors(),
        "format" => Formats(),
        "threshold" => Thresholds(),
        "coder" => Coders(),
        "resource" => Resources(),
        "policy" => "\nPath: [built-in]\n  Policy: Undefined\n    rights: None \n",
        "delegate" => "\nPath: [built-in]\n\nDelegate                Command\n" + Rule,
        "configure" => $"\nPath: [built-in]\n\nName                  Value\n{Rule}NAME                  MagickSharp\nQUANTUM_DEPTH         16\nVERSION               {PropertyText.Version}\n",
        "log" or "module" => "",
        "mime" => "\nPath: [built-in]\n\n" + Resource("mime.txt"),
        "locale" => "\nPath: [built-in]\n\n" + Resource("locale.txt"),
        _ => Section("lists.txt", name),
    };

    /// <summary>Whether a value is among the names of an option, compared as ParseCommandOption() does.</summary>
    public static bool Knows(string list, string value) => Section("lists.txt", list).Split('\n')
        .Any(l => l.Length > 0 && l.Replace("-", "").Equals(value.Replace("-", "").Replace("_", ""), StringComparison.OrdinalIgnoreCase));

    /// <summary>The name of a list that is the same without case and hyphens.</summary>
    public static string? Spelling(string list, string value) => Section("lists.txt", list).Split('\n')
        .FirstOrDefault(l => l.Length > 0 && l.Replace("-", "").Equals(value, StringComparison.OrdinalIgnoreCase));

    /// <summary>A part of a resource: what follows a line "== name" up to the next of these.</summary>
    private static string Resource(string name)
    {
        using StreamReader reader = new(typeof(Listings).Assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private static string Section(string resource, string name)
    {
        using StreamReader reader = new(typeof(Listings).Assembly.GetManifestResourceStream(resource)!);
        StringBuilder text = new();
        bool found = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("== ", StringComparison.Ordinal))
            {
                if (found) break;
                found = line.AsSpan(3).Equals(name, StringComparison.OrdinalIgnoreCase);
            }
            else if (found) text.Append(line).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>ListColorInfo()</summary>
    private static string Colors()
    {
        StringBuilder b = new("\nPath: [built-in]\n\nName                  Color                                         Compliance\n" + Rule);
        foreach ((string name, byte r, byte g, byte bl, bool opaque, byte compliance) in ColorNames.All.OrderBy(static c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            string color = $"srgb({r},{g},{bl})";
            b.Append($"{name,-21} {color,-45} {((compliance & 1) != 0 ? "SVG " : "")}{((compliance & 2) != 0 ? "X11 " : "")}{((compliance & 4) != 0 ? "XPM " : "")}\n");
        }
        return b.ToString();
    }

    /// <summary>ListMagickInfo(), for the formats of this library.</summary>
    private static string Formats()
    {
        StringBuilder b = new("   Format  Mode  Description\n" + Rule);
        foreach (string name in ImageFile.SupportedFormats.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            (bool reads, bool writes, bool several) = ImageFile.Abilities(name);
            b.Append($"{name,9}* {(reads ? 'r' : '-')}{(writes ? 'w' : '-')}{(writes && several ? '+' : '-')}   {FormatInfo.Find(name)?.Description}\n");
        }
        return b.Append("\n* native blob support\nr read support\nw write support\n+ support for multiple images\n").ToString();
    }

    /// <summary>ListCoderInfo(): formats that share the coder of another.</summary>
    private static string Coders()
    {
        StringBuilder b = new("\nPath: [built-in]\n\nMagick          Coder\n" + Rule);
        foreach (string name in ImageFile.SupportedFormats.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            if (ImageFile.Find(name)!.Formats.First() is { } first && first != name) b.Append($"{name,-15} {first}\n");
        return b.ToString();
    }

    /// <summary>ListThresholdMaps()</summary>
    private static string Thresholds()
    {
        StringBuilder b = new("\n   Threshold Maps for Ordered Dither Operations\n\nPath: [built-in]\n\nMap              Alias        Description\n----------------------------------------------------\n");
        foreach (ThresholdMap map in ThresholdMap.All) b.Append($"{map.Name,-16} {map.Alias ?? "",-12} {map.Description}\n");
        return b.ToString();
    }

    /// <summary>ListMagickResourceInfo(). Nothing but the size of images and the number of threads is limited here.</summary>
    private static string Resources()
    {
        GCMemoryInfo memory = GC.GetGCMemoryInfo();
        return $"""
            Resource limits:
              Width: {int.MaxValue / 1e9:0.####}GP
              Height: {int.MaxValue / 1e9:0.####}GP
              Area: unlimited
              List length: unlimited
              Memory: {memory.TotalAvailableMemoryBytes / (double)(1 << 30):0.##}GiB
              Map: 0B
              Disk: 0B
              File: unlimited
              Thread: {RowParallel.MaxThreads}
              Throttle: 0
              Time: unlimited

            """;
    }
}
