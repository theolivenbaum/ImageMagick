using System.Buffers.Binary;
using MagickSharp.Harness;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>The vector kernels must agree with the scalar MagickCore formulas for every input, tails included.</summary>
public class SampleConversionTests
{
    private static float[] Samples()
    {
        List<float> l = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1, -0f, 0.49999997f, 65534.5f, 65535, 65536, 1e30f];
        for (int i = 0; i < 65536; i++) { l.Add(i); l.Add(i + 0.5f); l.Add(MathF.BitDecrement(i + 0.5f)); }
        for (int i = 0; i < 256; i++) { l.Add(i * 257 + 128.5f); l.Add(MathF.BitDecrement(i * 257 + 128.5f)); l.Add(MathF.BitIncrement(i * 257 + 128.5f)); }
        return [.. l];
    }

    [Fact]
    public void QuantaToIntegers()
    {
        float[] q = Samples();
        byte[] b = new byte[q.Length], be = new byte[2 * q.Length], le = new byte[2 * q.Length];
        SampleConversion.ToBytes(q, b);
        SampleConversion.ToUInt16(q, be, true);
        SampleConversion.ToUInt16(q, le, false);
        for (int i = 0; i < q.Length; i++)
        {
            Assert.Equal(Quantum.ToByte(q[i]), b[i]);
            Assert.Equal(Quantum.ToUInt16(q[i]), BinaryPrimitives.ReadUInt16BigEndian(be.AsSpan(2 * i)));
            Assert.Equal(Quantum.ToUInt16(q[i]), BinaryPrimitives.ReadUInt16LittleEndian(le.AsSpan(2 * i)));
        }
    }

    [Fact]
    public void IntegersToQuanta()
    {
        byte[] b = [.. Enumerable.Range(0, 131).Select(i => (byte)(i * 7))];
        float[] q = new float[131], w = new float[65];
        SampleConversion.FromBytes(b, q);
        for (int i = 0; i < q.Length; i++) Assert.Equal(b[i] * 257f, q[i]);
        SampleConversion.FromUInt16(b.AsSpan(0, 130), w, true);
        for (int i = 0; i < w.Length; i++) Assert.Equal(BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2 * i)), w[i]);
        SampleConversion.FromUInt16(b.AsSpan(0, 130), w, false);
        for (int i = 0; i < w.Length; i++) Assert.Equal(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(2 * i)), w[i]);
    }

    [Theory]
    [CombinatorialLayouts]
    public void LayoutsRoundTrip(string channels, SampleLayout layout, SampleFormat format)
    {
        using Image image = TestImages.Generate($"noise:301x1:{channels}");
        byte[] packed = new byte[SampleConversion.RowBytes(301, layout, format)];
        SampleConversion.PackRow(image, 0, packed, layout, format);
        // Reference: one pixel at a time, by definition.
        int dc = SampleConversion.ChannelCount(layout), size = SampleConversion.BytesPerSample(format);
        for (int x = 0; x < 301; x++)
        {
            PixelColor p = image.GetPixel(x, 0);
            double luma = p.IsGray ? p.Red : 0.212656 * p.Red + 0.715158 * p.Green + 0.072186 * p.Blue;
            double[] e = layout switch
            {
                SampleLayout.Gray => [luma],
                SampleLayout.GrayAlpha => [luma, p.Alpha],
                SampleLayout.Rgb => [p.Red, p.Green, p.Blue],
                SampleLayout.Rgba => [p.Red, p.Green, p.Blue, p.Alpha],
                SampleLayout.Bgr => [p.Blue, p.Green, p.Red],
                _ => [p.Blue, p.Green, p.Red, p.Alpha],
            };
            for (int c = 0; c < dc; c++)
            {
                ReadOnlySpan<byte> s = packed.AsSpan((x * dc + c) * size);
                int actual = format switch
                {
                    SampleFormat.UInt8 => s[0],
                    SampleFormat.UInt16BigEndian => BinaryPrimitives.ReadUInt16BigEndian(s),
                    _ => BinaryPrimitives.ReadUInt16LittleEndian(s),
                };
                Assert.Equal(format == SampleFormat.UInt8 ? Quantum.ToByte((float)e[c]) : Quantum.ToUInt16((float)e[c]), actual);
            }
        }
        if (dc < 3) return;
        using Image back = image.CloneEmpty(301, 1);
        SampleConversion.UnpackRow(packed, layout, format, back, 0);
        for (int x = 0; x < 301; x++)
        {
            PixelColor p = image.GetPixel(x, 0), q = back.GetPixel(x, 0);
            Assert.Equal((p.Red, p.Green, p.Blue), (q.Red, q.Green, q.Blue));
            Assert.Equal(dc == 4 ? p.Alpha : Quantum.Range, q.Alpha);
        }
    }

    private sealed class CombinatorialLayoutsAttribute : Xunit.v3.DataAttribute
    {
        public override ValueTask<IReadOnlyCollection<ITheoryDataRow>> GetData(System.Reflection.MethodInfo method, Xunit.Sdk.DisposalTracker tracker)
        {
            List<ITheoryDataRow> rows = [];
            foreach (string c in (string[])["gray", "graya", "rgb", "rgba"])
                for (SampleLayout l = SampleLayout.Gray; l <= SampleLayout.Bgra; l++)
                    foreach (SampleFormat f in Enum.GetValues<SampleFormat>()) rows.Add(new TheoryDataRow(c, l, f));
            return new(rows);
        }
        public override bool SupportsDiscoveryEnumeration() => true;
    }
}
