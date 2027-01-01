using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

internal enum PsdMode { Bitmap = 0, Grayscale = 1, Indexed = 2, Rgb = 3, Cmyk = 4, Multichannel = 7, Duotone = 8, Lab = 9, /* Layers in TIFF files: no colour space of their own. */ Tiff = 10 }

internal enum PsdCompression { Raw = 0, Rle = 1, Zip = 2, ZipWithPrediction = 3 }

/// <summary>Adobe Photoshop, PSD and the large-document variant PSB (coders/psd.c).</summary>
internal sealed class PsdCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["PSD", "PSB"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("8BPS"u8);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings) => new PsdDecoder(data, settings).Decode();

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => new PsdEncoder(settings, format == "PSB").Encode(images, output);

    private static readonly (string Key, string Compose)[] BlendModes =
    [
        ("norm", "Over"), ("mul ", "Multiply"), ("diss", "Dissolve"), ("diff", "Difference"), ("dark", "Darken"), ("lite", "Lighten"),
        ("hue ", "Hue"), ("sat ", "Saturate"), ("colr", "Colorize"), ("lum ", "Luminize"), ("scrn", "Screen"), ("over", "Overlay"),
        ("hLit", "HardLight"), ("sLit", "SoftLight"), ("smud", "Exclusion"), ("div ", "ColorDodge"), ("idiv", "ColorBurn"),
        ("lbrn", "LinearBurn"), ("lddg", "LinearDodge"), ("lLit", "LinearLight"), ("vLit", "VividLight"), ("pLit", "PinLight"),
        ("hMix", "HardMix"),
    ];

    internal static string ComposeOf(string key)
        => Array.Find(BlendModes, m => m.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Compose ?? "Over";

    internal static string KeyOf(string? compose)
    {
        string name = (compose ?? "Over").Replace("-", "").Replace("_", "");
        return Array.Find(BlendModes, m => m.Compose.Equals(name, StringComparison.OrdinalIgnoreCase)).Key ?? "norm";
    }

    /// <summary>ApplyPSDLayerOpacity(): multiplies alpha by the opacity of a layer, or divides by it before writing.</summary>
    internal static void ApplyOpacity(Image image, double opacity, bool revert)
    {
        if (opacity == Quantum.Opaque) return;
        if (!image.HasAlpha) image.AddAlpha();
        int n = image.Channels, a = image.AlphaIndex;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                if (!revert) for (int i = a; i < row.Length; i += n) row[i] = (float)(Quantum.Scale * row[i] * opacity);
                else if (opacity > 0) for (int i = a; i < row.Length; i += n) row[i] = (float)((double)Quantum.Range * row[i] / opacity);
            }
        });
    }

    /// <summary>
    /// ApplyPSDOpacityMask(): multiplies alpha by the mask, or by its background outside of it; or divides by them before writing.
    /// </summary>
    internal static void ApplyMask(Image image, Image mask, long left, long top, bool isOpaqueAround, bool revert)
    {
        if (!image.HasAlpha) return;
        // Only the red channel of the background is set, so that it counts less. In gray images blue, which is 0, takes its place.
        double background = isOpaqueAround && !image.IsGray ? 0.212656 * Quantum.Range : 0;
        int n = image.Channels, a = image.AlphaIndex;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> row = image.MutableRow(y);
                long my = y - top;
                ReadOnlySpan<float> values = my >= 0 && my < mask.Height ? mask.Row((int)my) : default;
                for (int x = 0; x < image.Width; x++)
                {
                    long mx = x - left;
                    double intensity = mx < 0 || mx >= values.Length ? background : values[(int)mx];
                    ref float alpha = ref row[x * n + a];
                    if (!revert) alpha = (float)(intensity * (Quantum.Scale * alpha));
                    else if (intensity > 0) alpha = (float)(alpha / intensity * Quantum.Range);
                }
            }
        });
    }

    /// <summary>NegateCMYK(): Photoshop stores ink the other way round.</summary>
    internal static void Negate(Image image)
    {
        int n = image.Channels, colors = image.ColorChannels;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                for (int m = 0; m < image.MetaChannels; m++)
                {
                    Span<float> meta = image.MutableMetaRow(m, y);
                    System.Numerics.Tensors.TensorPrimitives.Subtract(Quantum.Range, meta, meta);
                }
                Span<float> row = image.MutableRow(y);
                if (n == colors) System.Numerics.Tensors.TensorPrimitives.Subtract(Quantum.Range, row, row);
                else for (int i = 0; i < row.Length; i += n) for (int c = 0; c < colors; c++) row[i + c] = Quantum.Range - row[i + c];
            }
        });
    }
}
