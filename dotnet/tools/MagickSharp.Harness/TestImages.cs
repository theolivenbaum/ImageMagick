using System.Collections.Concurrent;

namespace MagickSharp.Harness;

/// <summary>
/// Deterministic inputs. A spec is "kind:WxH:channels" joined by '+' for lists. Kinds: photo (gradients, edges, texture
/// and noise), flat (hard-edged shapes in few colours), noise. Channels: rgb, rgba, gray, graya, cmyk, bilevel.
/// "/N" after the channels adds N meta channels.
/// "file:path" loads a repository file through the oracle.
/// </summary>
public static class TestImages
{
    private static readonly ConcurrentDictionary<string, Lazy<string>> Files = new();

    /// <summary>Path (or +-joined paths) usable by the oracle.</summary>
    public static string Materialize(string spec) => string.Join('+', spec.Split('+').Select(MaterializeOne));

    public static List<Image> Load(string spec) =>
        [.. Materialize(spec).Split('+').SelectMany(MsfFile.Read)];

    private static string MaterializeOne(string spec) => Files.GetOrAdd(spec, s => new(() =>
    {
        string name = string.Concat(s.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Paths.Artifacts, "inputs")).FullName, name + ".msf");
        if (File.Exists(path)) return path;
        string temporary = $"{path}.{Environment.ProcessId}.tmp";
        if (s.StartsWith("file:", StringComparison.Ordinal))
        {
            using Oracle o = new();
            o.Send("read", Path.Combine(Paths.Repository, s[5..]), temporary);
        }
        else
        {
            using Image i = Generate(s);
            MsfFile.Write(temporary, [i]);
        }
        File.Move(temporary, path, overwrite: true);
        return path;
    })).Value;

    public static Image Generate(string spec)
    {
        string[] p = spec.Split(':');
        string[] size = p[1].Split('x');
        int w = int.Parse(size[0]), h = int.Parse(size[1]);
        string[] parts = (p.Length > 2 ? p[2] : "rgb").Split('/');
        string channels = parts[0];
        int meta = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        bool gray = channels.StartsWith("gray", StringComparison.Ordinal) || channels == "bilevel";
        if (channels is not ("rgb" or "rgba" or "gray" or "graya" or "cmyk" or "cmyka" or "bilevel")) throw new ArgumentException($"unknown channels '{channels}'");
        Image image = new(w, h, gray ? Colorspace.Gray : channels is "cmyk" or "cmyka" ? Colorspace.CMYK : Colorspace.sRGB,
            channels is "rgba" or "graya" or "cmyka", clear: false);
        if (meta > 0)
        {
            image.SetMetaChannels(meta);
            image.Attributes.Type = ImageType.Undefined; // as after any change of the pixel layout
        }
        uint state = 2463534242u ^ (uint)(w * 31 + h);
        for (int y = 0; y < h; y++)
        {
            Span<float> row = image.MutableRow(y);
            for (int x = 0; x < w; x++)
            {
                Span<float> q = row.Slice(x * image.Channels, image.Channels);
                double u = (double)x / w, v = (double)y / h;
                state ^= state << 13; state ^= state >> 17; state ^= state << 5;
                double noise = (state >> 8) / 16777216.0 - 0.5;
                bool disc = (u - 0.35) * (u - 0.35) + (v - 0.4) * (v - 0.4) < 0.04;
                bool bar = Math.Abs(u - 0.8 * v - 0.2) < 0.015;
                double texture = 0.08 * Math.Sin(x * 0.45) * Math.Cos(y * 0.31);
                for (int c = 0; c < image.ColorChannels; c++)
                {
                    double value = p[0] switch
                    {
                        "noise" => 0.5 + noise * ((c + 1) / (double)image.ColorChannels),
                        "flat" => disc ? 0.9 - 0.3 * c : bar ? 0.1 : ((x / 16 + y / 16) & 1) == 0 ? 0.3 + 0.2 * c : 0.7,
                        "photo" => 0.5 + 0.35 * Math.Sin(3.1 * u + c * 1.3 + 2.2 * v) + texture
                            + (disc ? 0.25 - 0.2 * c : 0) - (bar ? 0.4 : 0) + 0.03 * noise * (c + 1),
                        _ => throw new ArgumentException($"unknown test image kind '{p[0]}'"),
                    };
                    if (channels == "bilevel") value = value > 0.5 ? 1 : 0;
                    q[c] = (byte)(Math.Clamp(value, 0, 1) * 255 + 0.5) * 257f;
                }
                if (image.HasAlpha)
                {
                    double a = disc ? 0 : Math.Clamp(1.4 - 1.6 * u * v - (bar ? 0.5 : 0), 0, 1);
                    q[image.AlphaIndex] = (byte)(a * 255 + 0.5) * 257f;
                }
                for (int m = 0; m < meta; m++)
                {
                    double value = 0.5 + 0.3 * Math.Cos(2.3 * v - m + 4.1 * u) - texture + (bar ? 0.15 : 0) + 0.04 * noise * (m + 1);
                    image.MutableMetaRow(m, y)[x] = (byte)(Math.Clamp(value, 0, 1) * 255 + 0.5) * 257f;
                }
            }
        }
        return image;
    }
}
