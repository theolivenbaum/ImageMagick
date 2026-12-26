using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

/// <summary>
/// ReadOneMNGImage(): an animation of embedded PNG and JNG images. Like the original it knows positions, clipping, loops,
/// framing and magnification of object 0, but not delta images, cloned or pasted objects.
/// </summary>
internal sealed class MngDecoder(ReadOnlyMemory<byte> file, MagickSettings settings) : IDisposable
{
    internal static ReadOnlySpan<byte> Signature => [0x8a, 0x4d, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];

    private const int MaxObjects = 256, MaxLoopOperations = 1_000_000;

    private struct Box(long left, long right, long top, long bottom)
    {
        public long Left = left, Right = right, Top = top, Bottom = bottom;

        public readonly Box And(Box o) => new(Math.Max(Left, o.Left), Math.Min(Right, o.Right), Math.Max(Top, o.Top), Math.Min(Bottom, o.Bottom));

        /// <summary>mng_read_box()</summary>
        public static Box Read(Box previous, byte delta, ReadOnlySpan<byte> s)
        {
            Box b = new(I32(s), I32(s[4..]), I32(s[8..]), I32(s[12..]));
            return delta == 0 ? b : new(b.Left + previous.Left, b.Right + previous.Right, b.Top + previous.Top, b.Bottom + previous.Bottom);
        }
    }

    private struct Entity
    {
        public bool Exists, Frozen, Invisible;
        public long X, Y;
        public Box Clip;
    }

    private readonly List<Image> _frames = [];
    private readonly Entity[] _objects = new Entity[MaxObjects];
    private long _width, _height, _samples;
    private byte[]? _palette, _gamma, _primaries, _physical;
    private RenderingIntent? _intent;
    private PixelColor? _globalBackground;
    private PixelColor _background;
    private (int MethodX, int MethodY, int X, int Y, int Left, int Right, int Top, int Bottom) _magnify;

    private static int I32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32BigEndian(s);
    private static uint U32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);
    private static int U16(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16BigEndian(s);

    public void Dispose()
    {
        foreach (Image frame in _frames) frame.Dispose();
    }

    /// <summary>An error whose message ends with the name of the file, which is inserted later.</summary>
    internal static MagickException Error(string what) => new(what + " `'");

    /// <summary>Frames multiply through loops, and a header can announce any canvas: neither may use more memory than the data can justify.</summary>
    private void Reserve(long width, long height, long count = 1)
    {
        double samples = (double)width * height * 4 * count + 1024 * count;
        if (width * height > Array.MaxLength / 4 || _samples + samples > (1L << 23) + file.Length * 4096.0)
            throw new MagickException("cache resources exhausted");
        _samples += (long)samples;
    }

    /// <summary>What a file without visible images looks like.</summary>
    private void AddBackground()
    {
        Reserve(_width, _height);
        Image layer = new((int)_width, (int)_height, Colorspace.sRGB, clear: false);
        for (int y = 0; y < layer.Height; y++)
        {
            Span<float> row = layer.MutableRow(y);
            for (int i = 0; i < row.Length; i += 3) layer.SetPixel(row.Slice(i, 3), _background);
        }
        ImageAttributes a = layer.Attributes;
        (a.Depth, a.Background, a.Page) = (16, _background, new(0, 0, (int)_width, (int)_height));
        _frames.Add(layer);
    }

    public List<Image> Decode()
    {
        ReadOnlySpan<byte> data = file.Span;
        if (!data.StartsWith(Signature)) throw Error("improper image header");
        ByteReader r = new(data) { Position = 8 };
        for (int i = 0; i < MaxObjects; i++) _objects[i].Clip = new(0, int.MaxValue, 0, int.MaxValue);
        _objects[0].Exists = true;
        _background = settings.Background ?? new PixelColor(Quantum.Range, Quantum.Range, Quantum.Range);

        long[] loopJump = new long[256], loopCount = new long[256];
        bool[] loopActive = new bool[256];
        int skippingLoop = -1, loopOperations = 0, type = 0, id = 0, framing = 1, iterations = 1;
        bool first = true, insertLayers = false, skipToEnd = false, layer = false;
        long ticks = 100, defaultDelay = 0, delay = 0, finalDelay = 1, simplicity = 0, partWidth = 0, partHeight = 0;
        int found = 0;
        Box frame = default, clip = default, defaultBox = default, previousBox = default;

        for (long chunks = 0; ; chunks++)
        {
            // Nested loops could otherwise run for years.
            if (chunks > 20_000_000) throw Error("too many LOOP/ENDL ops");
            if (r.Remaining < 8) throw Error("corrupt image");
            int start = r.Position;
            uint length = r.U32BE(), name = r.U32BE();
            if (length > int.MaxValue || length > data.Length || length > r.Remaining) throw Error("corrupt image");
            ReadOnlySpan<byte> p = r.Take((int)length);
            r.Skip(Math.Min(4, r.Remaining));
            if (name == 0x4d454e44) break; // MEND
            if (name == 0x44484452) throw Error("delta-PNG is not supported"); // DHDR
            if (skipToEnd)
            {
                if (name == 0x49454e44) skipToEnd = false; // IEND
                continue;
            }
            switch (name)
            {
                case 0x4d484452: // MHDR
                    if (length != 28) throw Error("corrupt image");
                    (_width, _height, ticks) = (U32(p), U32(p[4..]), U32(p[8..]));
                    if (_width > 65535 || _height > 65535) throw new MagickException("width or height exceeds limit");
                    delay = defaultDelay = ticks == 0 ? 0 : 100 / ticks;
                    simplicity = U32(p[24..]);
                    type = simplicity != 0 && (simplicity | 9) == 9 ? 3 : simplicity != 0 && (simplicity | 11) == 11 ? 2 : 1;
                    if (type != 3) insertLayers = true;
                    frame = clip = defaultBox = previousBox = new(0, _width, 0, _height);
                    for (int i = 0; i < MaxObjects; i++) _objects[i].Clip = frame;
                    continue;
                case 0x5445524d: // TERM
                    if (length <= 9 || p[0] != 3) continue;
                    finalDelay = U32(p[2..]);
                    uint repeat = U32(p[6..]);
                    iterations = repeat >= int.MaxValue ? 0 : (int)repeat;
                    if (_frames.Count > 0) _frames[^1].Attributes.Iterations = iterations;
                    continue;
                case 0x44454649: // DEFI
                    if (type == 3) throw Error("DEFI chunk found in MNG-VLC datastream");
                    if (length < 2) throw Error("corrupt image");
                    id = U16(p);
                    if (type == 2 && id != 0) throw Error("Nonzero object_id in MNG-LC datastream");
                    if (id >= MaxObjects) throw Error("object id too large");
                    ref Entity defined = ref _objects[id];
                    if (defined.Exists && defined.Frozen) throw Error("DEFI cannot redefine a frozen MNG object");
                    defined.Exists = true;
                    if (length > 2) defined.Invisible = p[2] != 0;
                    if (length > 11) (defined.X, defined.Y) = (I32(p[4..]), I32(p[8..]));
                    if (length > 27) defined.Clip = Box.Read(frame, 0, p[12..]);
                    continue;
                case 0x624b4744: // bKGD
                    _globalBackground = length > 5 ? Color16(p) : null;
                    continue;
                case 0x4241434b: // BACK
                    if (length > 6 && p[6] != 0) _background = Color16(p);
                    continue;
                case 0x504c5445: _palette = length is > 0 and < 769 ? p[..(int)(length / 3 * 3)].ToArray() : null; continue;
                case 0x67414d41: _gamma = length == 4 ? p.ToArray() : null; continue;
                case 0x6348524d: _primaries = length == 32 ? p.ToArray() : null; continue;
                case 0x73524742: _intent = length != 0 ? PngDecoder.IntentOf(p[0]) : null; continue;
                case 0x70485973: _physical = length > 8 ? p[..9].ToArray() : null; continue;
                case 0x4652414d: // FRAM
                    if (type == 3) throw Error("FRAM chunk found in MNG-VLC datastream");
                    if (framing is 2 or 4 && _frames.Count > 0) _frames[^1].Attributes.Delay = Delay(delay);
                    delay = defaultDelay;
                    Box box = defaultBox;
                    if (length != 0 && p[0] != 0) framing = p[0];
                    if (length > 6) ReadFraming(p, ref box);
                    clip = box.And(frame);
                    partWidth = Math.Max(clip.Right - clip.Left, 0);
                    partHeight = Math.Max(clip.Bottom - clip.Top, 0);
                    if (insertLayers && framing == 4 && partWidth > 0 && partHeight > 0) layer = true;
                    continue;
                case 0x434c4950: // CLIP
                    if (length <= 3) continue;
                    for (int i = U16(p); i <= Math.Min(U16(p[2..]), MaxObjects - 1); i++)
                        if (_objects[i] is { Exists: true, Frozen: false } && length >= 21) _objects[i].Clip = Box.Read(_objects[i].Clip, p[4], p[5..]);
                    continue;
                case 0x53415645: // SAVE
                    for (int i = 1; i < MaxObjects; i++) if (_objects[i].Exists) _objects[i].Frozen = true;
                    continue;
                case 0x44495343 or 0x5345454b: // DISC, SEEK
                    if (length == 0 || length % 2 != 0 || name == 0x5345454b) for (int i = 1; i < MaxObjects; i++) Discard(i);
                    else for (int j = 1; j < length; j += 2) Discard(U16(p[(j - 1)..]));
                    continue;
                case 0x4d4f5645: // MOVE
                    if (length <= 12) continue;
                    for (int i = U16(p); i <= Math.Min(U16(p[2..]), MaxObjects - 1); i++)
                    {
                        if (_objects[i] is not { Exists: true, Frozen: false }) continue;
                        long x = I32(p[5..]), y = I32(p[9..]);
                        (_objects[i].X, _objects[i].Y) = p[4] == 0 ? (x, y) : (x + _objects[i].X, y + _objects[i].Y);
                    }
                    continue;
                case 0x4c4f4f50: // LOOP
                    if (loopOperations++ > MaxLoopOperations) throw Error("too many LOOP/ENDL ops");
                    if (length <= 4) continue;
                    loopActive[p[0]] = true;
                    long count = U32(p[1..]);
                    if (count == 0) skippingLoop = p[0];
                    else (loopJump[p[0]], loopCount[p[0]]) = (r.Position, Math.Min(count, int.MaxValue));
                    continue;
                case 0x454e444c: // ENDL
                    if (loopOperations++ > MaxLoopOperations) throw Error("too many LOOP/ENDL ops");
                    if (length == 0) continue;
                    if (skippingLoop >= 0)
                    {
                        if (skippingLoop == p[0]) (skippingLoop, loopActive[p[0]]) = (-1, false);
                    }
                    else if (loopActive[p[0]])
                    {
                        if (--loopCount[p[0]] > 0) r.Position = (int)loopJump[p[0]];
                        else loopActive[p[0]] = false;
                    }
                    continue;
                case 0x4d41474e: ReadMagnification(p); continue;
                case 0x434c4f4e: throw Error("CLON is not implemented yet");
                case 0x50415354: throw Error("PAST is not implemented yet");
                case 0x53484f57: throw Error("SHOW is not implemented yet");
                case 0x70485967: throw Error("pHYg is not implemented.");
                case 0x42415349: throw Error("BASI is not implemented yet");
                case 0x49484452 or 0x4a484452: break; // IHDR, JHDR
                default: continue;
            }

            _objects[id].Exists = true;
            if (_objects[id].Invisible)
            {
                skipToEnd = true;
                continue;
            }
            if (length < 8) throw Error("improper image header");
            long width = U32(p), height = U32(p[4..]);
            // The original has code that puts a layer of the background colour in front of images that do not cover it. It only
            // starts another image in the list if pixels were written directly to the last, which is not so for these layers:
            // the image that follows takes their place, and all that remains is the background colour.
            if (insertLayers && type != 0 && first
                && (clip.Left > 0 || clip.Top > 0 || width < _width || clip.Right < _width || height < _height || clip.Bottom < _height)) layer = true;
            if (insertLayers && framing == 3 && partWidth > 0 && partHeight > 0 && (simplicity == 0 || (simplicity & 8) != 0)) layer = true;
            first = false;

            r.Position = start;
            Reserve(width, height);
            Image image = name == 0x49484452 ? DecodePng(ref r, layer) : JngDecoder.Decode(ref r);
            layer = false;
            _frames.Add(image);
            found++;
            ImageAttributes a = image.Attributes;
            if (framing is 1 or 3)
            {
                a.Delay = Delay(delay);
                delay = defaultDelay;
            }
            a.Dispose = framing == 3 ? DisposeMethod.Background : DisposeMethod.None;
            a.Iterations = iterations;
            a.Page = new((int)_objects[id].X, (int)_objects[id].Y, (int)_width, (int)_height);
            if (name == 0x49484452 && (a.Page.X != 0 || a.Page.Y != 0 || a.Page.Width != image.Width || a.Page.Height != image.Height))
                a.Properties["png:caNv"] = string.Create(CultureInfo.InvariantCulture, $"width={a.Page.Width}, height={a.Page.Height}, x_offset={a.Page.X}, y_offset={a.Page.Y}");
            if (type != 0)
            {
                Magnify();
                Clip(id, clip.And(frame));
            }
            else (_width, _height, frame, clip) = (image.Width, image.Height, new(0, image.Width, 0, image.Height), new(0, image.Width, 0, image.Height));
            if (_frames[^1].Attributes.Depth > 8) _frames[^1].Attributes.Depth = 16;
        }

        if (insertLayers && found == 0 && _width > 0 && _height > 0)
        {
            AddBackground();
            found++;
        }
        if (found == 0) throw Error("No visible images in file");
        return Finish(iterations, ticks != 0 ? 100 * finalDelay / ticks : finalDelay, insertLayers);

        void ReadFraming(ReadOnlySpan<byte> p, ref Box box)
        {
            int i = 1;
            while (i < p.Length && p[i] != 0) i++;
            i++;
            if (i >= p.Length - 4) return;
            byte changeDelay = p[i], changeTimeout = p[i + 1], changeClipping = p[i + 2];
            i += 4;
            if (changeDelay != 0 && i + 4 <= p.Length)
            {
                delay = ticks != 0 ? 100L * U32(p[i..]) / ticks : int.MaxValue;
                if (changeDelay == 2) defaultDelay = delay;
                i += 4;
            }
            if (changeTimeout != 0 && i + 4 <= p.Length) i += 4;
            if (changeClipping == 0 || i >= p.Length - 16) return;
            previousBox = box = Box.Read(previousBox, p[i], p[(i + 1)..]);
            if (changeClipping == 2) defaultBox = box;
        }
    }

    private static int Delay(long delay) => (int)Math.Clamp(delay, 0, int.MaxValue);

    private static PixelColor Color16(ReadOnlySpan<byte> p) => new(U16(p), U16(p[2..]), U16(p[4..]));

    private void Discard(int i)
    {
        if (i is > 0 and < MaxObjects && _objects[i] is { Exists: true, Frozen: false }) _objects[i] = new() { Clip = new(0, int.MaxValue, 0, int.MaxValue) };
    }

    private List<Image> Finish(int iterations, long finalDelay, bool insertLayers)
    {
        long lastDelay = 0;
        for (int i = 0; i + 1 < _frames.Count; i++) if (_frames[i].Attributes.Delay != 0) lastDelay = _frames[i].Attributes.Delay;
        _frames[^1].Attributes.Iterations = iterations;
        _frames[^1].Attributes.Delay = Delay(Math.Max(finalDelay, lastDelay));
        List<Image> result = [.. _frames];
        if (insertLayers && result.Count > 1)
        {
            Reserve(_width, _height, result.Count);
            List<Image> full = ImageLayers.Coalesce(result);
            result = [];
            for (int i = 0; i < full.Count; i++)
            {
                full[i].Attributes.IsDetached = true;
                full[i].Attributes.Page = new(0, 0, (int)_width, (int)_height);
                // Layers that are not shown for any time are only steps towards the next one.
                if (i + 1 < full.Count && full[i].Attributes.Delay == 0) full[i].Dispose();
                else result.Add(full[i]);
            }
        }
        else _frames.Clear();
        for (int i = 0; i < result.Count; i++) result[i].Attributes.Scene = i;
        result[^1].Attributes.Dispose = DisposeMethod.Background;
        return result;
    }

    /// <summary>Makes a PNG file of an embedded image, with the chunks that it shares with others.</summary>
    private Image DecodePng(ref ByteReader r, bool followsLayer)
    {
        using PooledBufferWriter png = new();
        png.Write(PngCoder.Signature);
        int start = r.Position;
        bool gamma = false, primaries = false, physical = false, background = false, intent = false, emptyPalette = false, inData = false;
        for (int pass = 0; pass < 2; pass++)
        {
            r.Position = start;
            while (true)
            {
                int at = r.Position;
                uint length = r.U32BE(), name = r.U32BE();
                if (length > r.Remaining) throw CoderSupport.Truncated();
                r.Skip((int)length);
                r.Skip(4);
                if (pass == 0)
                {
                    switch (name)
                    {
                        case 0x67414d41: gamma = true; break;
                        case 0x73524742: intent = gamma = primaries = true; break;
                        case 0x6348524d: primaries = true; break;
                        case 0x70485973: physical = true; break;
                        case 0x624b4744: background = true; break;
                        case 0x504c5445: emptyPalette |= length == 0; break;
                    }
                }
                else
                {
                    if (name == 0x49444154 && !inData)
                    {
                        inData = true;
                        if (!physical && _physical is not null) PngEncoder.Chunk(png, "pHYs"u8, _physical);
                    }
                    if (name == 0x504c5445 && length == 0)
                    {
                        if (_palette is null) throw Error("No global PLTE in file");
                        PngEncoder.Chunk(png, "PLTE"u8, _palette);
                    }
                    else png.Write(file.Span[at..r.Position]);
                    if (name == 0x49484452)
                    {
                        if (!gamma && _gamma is not null) PngEncoder.Chunk(png, "gAMA"u8, _gamma);
                        if (!primaries && _primaries is not null) PngEncoder.Chunk(png, "cHRM"u8, _primaries);
                    }
                }
                if (name == 0x49454e44) break;
            }
        }
        Image image = new PngDecoder(png.WrittenMemory, settings) { IsEmbedded = true }.Decode();
        ImageAttributes a = image.Attributes;
        if (!gamma && _gamma is not null) a.Properties.Remove("png:gAMA");
        if (!intent && _intent is { } shared && a.RenderingIntent == RenderingIntent.Undefined) a.RenderingIntent = shared;
        if (!background && (_globalBackground ?? (followsLayer ? _background : null)) is { } color) a.Background = color;
        return image;
    }

    /// <summary>Cuts the last image to its visible part.</summary>
    private void Clip(int id, Box clip)
    {
        Image image = _frames[^1];
        (long x, long y) = (_objects[id].X, _objects[id].Y);
        Box whole = new(x, image.Width + x, y, image.Height + y), part = whole.And(clip).And(_objects[id].Clip);
        if (part.Left == whole.Left && part.Right == whole.Right && part.Top == whole.Top && part.Bottom == whole.Bottom) return;
        Rect page = new(0, 0, (int)_width, (int)_height);
        Image result;
        if (part.Left < part.Right && part.Top < part.Bottom)
        {
            image.Attributes.Page = new(0, 0, image.Width, image.Height);
            result = Cropper.Crop(image, new((int)(part.Left - x), (int)(part.Top - y), (int)(part.Right - part.Left), (int)(part.Bottom - part.Top)));
            (page.X, page.Y) = ((int)part.Left, (int)part.Top);
        }
        else result = image.CloneEmpty(1, 1, image.Colorspace, hasAlpha: true, clear: true);
        result.Attributes.Page = page;
        image.Dispose();
        _frames[^1] = result;
    }

    private void ReadMagnification(ReadOnlySpan<byte> p)
    {
        int firstObject = p.Length > 1 ? U16(p) : 0, lastObject = p.Length > 3 ? U16(p[2..]) : firstObject;
        if (firstObject != 0 || lastObject != 0) throw Error("MAGN is not implemented yet for nonzero objects");
        int methodX = p.Length > 4 ? p[4] : 0, x = Factor(p, 5, 1), y = Factor(p, 7, x);
        int left = Factor(p, 9, x), right = Factor(p, 11, x), top = Factor(p, 13, y), bottom = Factor(p, 15, y), methodY = p.Length > 17 ? p[17] : methodX;
        if (methodX > 5 || methodY > 5) throw Error("Unknown MAGN method in MNG datastream");
        _magnify = (methodX, methodY, x, y, left, right, top, bottom);

        static int Factor(ReadOnlySpan<byte> p, int at, int otherwise) => p.Length > at + 1 ? Math.Max(U16(p[at..]), 1) : otherwise;
    }

    /// <summary>The source sample and the step after it, for each sample along one side of a magnified image.</summary>
    private static (int[] Source, int[] Step, int[] Steps) Plan(int size, int method, int first, int middle, int last)
    {
        // The original's overflow check also fails for a factor of 1 here.
        if (method > 1 && size > 3 && middle == 1) throw Error("improper image header");
        long total = 0;
        int[] counts = new int[size];
        for (int i = 0; i < size; i++)
        {
            counts[i] = i == 0 ? first : method > 1 && i == size - 2 ? last : method <= 1 && i == size - 1 ? last : method > 1 && i == size - 1 ? 1 : middle;
            total += counts[i];
        }
        if (total > int.MaxValue / 8) throw Error("improper image header");
        int[] source = new int[total], step = new int[total], steps = new int[total];
        for (int i = 0, k = 0; i < size; i++)
            for (int j = 0; j < counts[i]; j++, k++) (source[k], step[k], steps[k]) = (i, j, counts[i]);
        return (source, step, steps);
    }

    /// <summary>MAGN: repeats samples (1), interpolates (2), takes the nearest (3) or treats colours and alpha differently (4, 5).</summary>
    private void Magnify()
    {
        if (_magnify.MethodX is < 1 or > 5 || _magnify.MethodY is < 1 or > 5) return;
        Image image = _frames[^1];
        if (image.Width == 1) _magnify.MethodX = 1;
        if (image.Height == 1) _magnify.MethodY = 1;
        (int[] Source, int[] Step, int[] Steps) h = Plan(image.Width, _magnify.MethodX, _magnify.Left, _magnify.X, _magnify.Right);
        (int[] Source, int[] Step, int[] Steps) v = Plan(image.Height, _magnify.MethodY, _magnify.Top, _magnify.Y, _magnify.Bottom);
        if (h.Source.Length <= image.Width && v.Source.Length <= image.Height) return;
        Reserve(h.Source.Length, v.Source.Length);
        int methodX = _magnify.MethodX, methodY = _magnify.MethodY, channels = image.Channels, alpha = image.HasAlpha ? channels - 1 : -1, stride = image.Stride;
        if (alpha < 0)
        {
            if (methodX > 3) methodX -= 2;
            if (methodY > 3) methodY -= 2;
        }
        Image large = image.CloneEmpty(h.Source.Length, v.Source.Length);
        large.Attributes.Depth = 16;
        large.Attributes.StorageClass = StorageClass.Direct;
        RowParallel.ForRange(large.Height, large.Stride, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(stride);
            Span<float> row = rented.AsSpan(0, stride);
            for (int y = from; y < to; y++)
            {
                int at = v.Source[y];
                ReadOnlySpan<float> a = image.Row(at), b = image.Row(Math.Min(at + 1, image.Height - 1));
                for (int i = 0; i < row.Length; i++) row[i] = Mix(a[i], b[i], methodY, i % channels == alpha, v.Step[y], v.Steps[y]);
                Span<float> t = large.MutableRow(y);
                for (int x = 0, k = 0; x < h.Source.Length; x++)
                {
                    int s = h.Source[x] * channels, n = Math.Min(s + channels, stride - channels);
                    for (int c = 0; c < channels; c++, k++) t[k] = Mix(row[s + c], row[n + c], methodX, c == alpha, h.Step[x], h.Steps[x]);
                }
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        _frames[^1] = large;
        image.Dispose();
    }

    /// <summary>MagnifyMNGPixel()</summary>
    private static float Mix(float a, float b, int method, bool isAlpha, int step, int steps)
    {
        if (method <= 1 || step == 0) return Quantum.ClampPixel(a);
        bool linear = method == 2 || method == (isAlpha ? 5 : 4);
        return Quantum.ClampPixel(linear ? (float)(a + (double)step * ((double)b - a) / steps) : step < (steps + 1) / 2 ? a : b);
    }
}
