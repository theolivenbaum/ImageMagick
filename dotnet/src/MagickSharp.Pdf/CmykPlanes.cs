using XRay.Pdf.Graphics;

namespace MagickSharp.Pdf;

/// <summary>
/// X-Ray draws in RGB only. A CMYK image is therefore drawn twice, with these colour conversions: once with cyan, magenta and
/// yellow in the place of red, green and blue (inverted, so that the paper is white), and once with black.
/// </summary>
internal sealed class CmykPlanes(bool black, bool simple) : IColorManagement
{
    public IColorConverter CreateConverter(PdfColorSpace source, ColorConversion conversion)
    {
        IColorManagement managed = ManagedColorManagement.Default;
        // Luminosity masks and the like stay what they are.
        if (conversion.Target != DeviceColorModel.Rgb) return managed.CreateConverter(source, conversion);
        bool device = source is PdfDeviceCmykColorSpace or PdfIccBasedColorSpace { ComponentCount: 4 };
        // Colours of PostScript come as RGB by the simple formula, which is reversed here.
        IColorConverter? inner = device ? null : managed.CreateConverter(source, conversion with { Target = simple ? DeviceColorModel.Rgb : DeviceColorModel.Cmyk });
        return new Converter(inner, source.ComponentCount, black);
    }

    private sealed class Converter(IColorConverter? inner, int inputs, bool black) : IColorConverter
    {
        private const int Batch = 64;

        public int InputCount => inputs;
        public int OutputCount => 3;

        public void Convert(ReadOnlySpan<float> source, Span<float> destination, int count)
        {
            Span<float> scratch = stackalloc float[Batch * 4];
            for (int done = 0; done < count;)
            {
                int n = Math.Min(count - done, Batch);
                ReadOnlySpan<float> input = source.Slice(done * inputs, n * inputs);
                Span<float> output = destination.Slice(done * 3, n * 3);
                done += n;
                if (inner is not { OutputCount: 3 })
                {
                    if (inner is not null) inner.Convert(input, scratch, n);
                    Split(inner is null ? input : scratch, output, n);
                    continue;
                }
                inner.Convert(input, scratch, n);
                for (int i = 0; i < n; i++)
                {
                    float r = scratch[i * 3], g = scratch[i * 3 + 1], b = scratch[i * 3 + 2], white = Math.Max(r, Math.Max(g, b));
                    Span<float> o = output.Slice(i * 3, 3);
                    if (black) o.Fill(white);
                    else (o[0], o[1], o[2]) = (1 - white + r, 1 - white + g, 1 - white + b);
                }
            }
        }

        private void Split(ReadOnlySpan<float> cmyk, Span<float> output, int count)
        {
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<float> c = cmyk.Slice(i * 4, 4);
                Span<float> o = output.Slice(i * 3, 3);
                if (black) o.Fill(1 - c[3]);
                else (o[0], o[1], o[2]) = (1 - c[0], 1 - c[1], 1 - c[2]);
            }
        }
    }
}
