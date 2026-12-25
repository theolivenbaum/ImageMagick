using MagickSharp.Coders.JpegXl;
using MagickSharp.Coders.Metadata;

namespace MagickSharp.Coders
{
    internal static partial class BuiltinCoders
    {
        static partial void RegisterJxl(List<IImageCoder> coders) => coders.Add(new JxlCoder());
    }
}

namespace MagickSharp.Coders.JpegXl
{
    /// <summary>Port of coders/jxl.c on top of a managed JPEG XL codec.</summary>
    internal sealed partial class JxlCoder : IImageCoder
    {
        public IReadOnlyList<string> Formats { get; } = ["JXL"];
        public bool CanWrite => false;

        public bool Matches(ReadOnlySpan<byte> header) => header is [0xFF, 0x0A, ..] || header.StartsWith(JxlContainer.Signature);

        public void Write(IReadOnlyList<Image> images, System.Buffers.IBufferWriter<byte> output, string format, MagickSettings settings) => throw new NotSupportedException();

        public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        {
            if (data.Length < 2) throw CoderSupport.Truncated();
            JxlContainer container = new(data);
            ReadOnlyMemory<byte> stream = container.Codestream;
            JxlBitReader br = new(stream.Span);
            JxlMetadata m = JxlMetadata.Read(ref br);
            br.JumpToByteBoundary();
            br.Check();
            long at = br.BitsConsumed / 8;
            if (m.HasAnimation && m.HasTimecodes) throw new MagickException("no decode delegate for this image format: animation with time codes");

            bool asFloat = m.Depth.Bits > 16 || m.Depth.Bits > 8 && string.Equals(settings.Option("quantum:format") ?? (m.Depth.IsFloat ? "floating-point" : ""), "floating-point", StringComparison.OrdinalIgnoreCase);
            // An XYB picture whose profile is not one of the enumerated spaces becomes sRGB, except for float output.
            JxlColorEncoding? preferred = m.IsXyb && !asFloat && m.Color.WantsIcc ? JxlColorEncoding.Create(m.Color.IsGray, linear: false) : null;
            JxlOutputColor color = new(m, preferred);
            JxlDecoderState state = new(m, color)
            {
                MaxSample = asFloat ? 0 : m.Depth.Bits > 8 ? 65535 : 255,
                DataLength = stream.Length,
                Colorspace = SpaceOf(m, color.Encoding),
            };
            byte[] icc = (color.Encoding.WantsIcc ? color.Encoding.Icc : JxlIcc.Create(color.Encoding)) ?? throw CoderSupport.Corrupt("color encoding");
            List<Image> images = [];
            try
            {
                if (m.Preview is not null) at = new JxlFrame(state, stream, at, true).End;
                while (true)
                {
                    JxlFrame frame = new(state, stream, at, false);
                    JxlFrameHeader h = frame.Header;
                    bool display = h.IsShown && (h.IsLast || h.Duration > 0);
                    if (display) (state.VisibleFrames, state.InvisibleFrames) = (state.VisibleFrames + 1, 0);
                    else state.InvisibleFrames++;
                    Image? image = frame.Decode(display);
                    if (image is not null)
                    {
                        images.Add(image);
                        SetAttributes(image, m, color.Encoding, icc, h, asFloat);
                    }
                    at = frame.End;
                    if (h.IsLast) break;
                }
                byte[]? exif = container.Exif is null ? null : JxlContainer.PatchExif(container.Exif);
                foreach (Image image in images)
                {
                    if (exif is { Length: > 0 }) ProfileReader.Set(image.Attributes, "exif", exif);
                    if (container.Xmp is { Length: > 0 }) ProfileReader.Set(image.Attributes, "xmp", container.Xmp);
                }
                return images;
            }
            catch
            {
                foreach (Image image in images) image.Dispose();
                throw;
            }
            finally
            {
                state.Release();
            }
        }

        private static Colorspace SpaceOf(JxlMetadata m, JxlColorEncoding c)
        {
            if (c.WantsIcc) return m.Color.IsGray ? Colorspace.Gray : Colorspace.sRGB;
            return c.IsGray ? c.IsLinear ? Colorspace.LinearGray : Colorspace.Gray : c.IsLinear ? Colorspace.RGB : Colorspace.sRGB;
        }

        private static void SetAttributes(Image image, JxlMetadata m, JxlColorEncoding c, byte[] icc, JxlFrameHeader h, bool asFloat)
        {
            ImageAttributes a = image.Attributes;
            a.Depth = m.Depth.Bits;
            if (m.Depth.ExponentBits != 0) a.Properties["quantum:format"] = "floating-point";
            a.Orientation = m.Orientation switch
            {
                2 => Orientation.TopRight, 3 => Orientation.BottomRight, 4 => Orientation.BottomLeft, 5 => Orientation.LeftTop,
                6 => Orientation.RightTop, 7 => Orientation.RightBottom, 8 => Orientation.LeftBottom, _ => Orientation.TopLeft,
            };
            if (m.HasAnimation)
            {
                a.TicksPerSecond = m.TicksNumerator;
                a.Iterations = m.Loops;
                if (m.AlphaChannel >= 0) a.Dispose = DisposeMethod.Background;
            }
            long delay = h.Duration;
            if (m.HasAnimation && m.TicksDenominator > 0) delay *= m.TicksDenominator;
            a.Delay = (int)Math.Min(delay, int.MaxValue);
            if (!c.WantsIcc)
            {
                if (c.IsLinear) a.Gamma = 1;
                Chromaticity p = a.Chromaticity;
                if (c.WhitePoint == JxlWhitePoint.Custom) p = p with { WhiteX = c.White.X, WhiteY = c.White.Y };
                if (c.HasPrimaries && c.Primaries == JxlPrimaries.Custom)
                {
                    double[] v = c.PrimariesXy;
                    p = p with { RedX = v[0], RedY = v[1], GreenX = v[2], GreenY = v[3], BlueX = v[4], BlueY = v[5] };
                }
                a.Chromaticity = p;
                if (c.GammaUnits != 0) a.Gamma = c.Gamma;
                a.RenderingIntent = c.Intent switch
                {
                    0 => RenderingIntent.Perceptual, 1 => RenderingIntent.Relative, 2 => RenderingIntent.Saturation, _ => RenderingIntent.Absolute,
                };
            }
            ProfileReader.Set(a, "icc", icc);
        }
    }
}
