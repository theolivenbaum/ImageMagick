using System.Buffers;
using System.Runtime.InteropServices;

namespace MagickSharp.Coders.Lossy;

// Port of the animation encoder of libwebp 1.3.2 (src/mux/anim_encode.c), Copyright 2014 Google Inc. See licenses/libwebp.txt.
internal sealed partial class WebPCoder
{
    /// <summary>
    /// WebPAnimEncoder as WriteAnimatedWEBPImage() sets it up: every frame is coded as the part that changed, now and then
    /// also as a whole picture, and the shorter way to place whole pictures wins.
    /// </summary>
    private sealed class AnimationEncoder : IDisposable
    {
        private const int MaxDuration = 1 << 24;
        private const long Infinite = 1L << 32;

        /// <summary>A frame as a part, and as a whole picture if that is an alternative.</summary>
        private sealed class Candidates
        {
            internal AnimationFrame Part, Whole;
            internal bool IsWhole;
            internal ref AnimationFrame Chosen => ref IsWhole ? ref Whole : ref Part;
        }

        private readonly int _width, _height, _size, _least, _most, _difference;
        private readonly WebPConfig _config, _blended;
        private readonly uint[] _previous, _disposed, _canvas, _part;
        private uint[] _current = [];
        private bool _modified = true, _first = true, _undecided;
        private readonly List<Candidates> _waiting = [];
        private int _flush, _whole = -1, _sinceWhole;
        private long _bestDelta = Infinite;
        private Rect _previousArea;

        internal List<AnimationFrame> Frames { get; } = [];

        internal AnimationEncoder(int width, int height, WebPConfig config)
        {
            (_width, _height, _size, _config) = (width, height, width * height, config);
            (_least, _most) = config.Lossless ? (9, 17) : (3, 5);
            double root = Math.Pow(config.Quality / 100.0, 0.5);
            _difference = (int)(31 * (1 - root) + root + 0.5);
            _blended = config.WithoutFilter();
            _previous = ArrayPool<uint>.Shared.Rent(_size);
            _disposed = ArrayPool<uint>.Shared.Rent(_size);
            _canvas = ArrayPool<uint>.Shared.Rent(_size);
            _part = ArrayPool<uint>.Shared.Rent(_size);
            _previous.AsSpan(0, _size).Clear();
        }

        public void Dispose()
        {
            foreach (uint[] a in (ReadOnlySpan<uint[]>)[_previous, _disposed, _canvas, _part]) ArrayPool<uint>.Shared.Return(a);
        }

        /// <summary>WebPAnimEncoderAdd()</summary>
        internal void Add(uint[] frame, int previousDuration)
        {
            if (!_first) Extend(previousDuration);
            _current = frame;
            _modified = true;
            CopyCurrent();
            Cache();
            Flush();
        }

        internal void Finish(int previousDuration)
        {
            Extend(previousDuration);
            _flush = _waiting.Count;
            Flush();
        }

        /// <summary>IncreasePreviousDuration()</summary>
        private void Extend(int duration)
        {
            if (duration >= MaxDuration) throw new MagickException("ERROR adding frame: timestamps must be non-decreasing.");
            Candidates last = _waiting[^1];
            int sum = last.Part.Duration + duration;
            if (sum < MaxDuration)
            {
                last.Part.Duration = last.Whole.Duration = sum;
                return;
            }
            // Too long for one frame: a transparent pixel takes the rest.
            Encoded pixel = _config.Lossless ? new([0x2f, 0, 0, 0, 0x10, 0x88, 0x88, 0x08], null, true, true)
                : new([0x30, 0x01, 0, 0x9d, 0x01, 0x2a, 1, 0, 1, 0, 2, 0, 0x34, 0x25, 0xa4, 0, 3, 0x70, 0, 0xfe, 0xfb, 0xfd, 0x50, 0], [0, 0], false, true);
            _waiting.Add(new() { Part = new() { Image = pixel, Width = 1, Height = 1, Duration = duration, Blend = true } });
            _sinceWhole++;
            _flush = _waiting.Count - 1;
            _undecided = false;
            _previousArea = new(0, 0, 1, 1);
            if (_waiting.Count == Math.Max(_most - _least + 1, 2)) Flush();
        }

        private void Flush()
        {
            for (; _flush > 0; _flush--)
            {
                Frames.Add(_waiting[0].Chosen);
                _waiting.RemoveAt(0);
                if (_whole >= 0) _whole--;
            }
        }

        private void CopyCurrent()
        {
            if (!_modified) return;
            _current.AsSpan(0, _size).CopyTo(_canvas);
            _modified = false;
        }

        /// <summary>CacheFrame()</summary>
        private void Cache()
        {
            Candidates frame = new();
            int position = _waiting.Count;
            _waiting.Add(frame);
            if (_first)
            {
                Code(frame, whole: true);
                frame.IsWhole = true;
                _flush = _sinceWhole = 0;
                _undecided = false;
            }
            else
            {
                _sinceWhole++;
                if (!Code(frame, whole: false))
                {
                    // Nothing has changed: the frame before is only shown longer.
                    _waiting.RemoveAt(position);
                    _sinceWhole--;
                    return;
                }
                if (_sinceWhole <= _least)
                {
                    _flush = position;
                    _undecided = false;
                }
                else
                {
                    Rect part = _previousArea;
                    Code(frame, whole: true);
                    Rect whole = _previousArea;
                    long delta = frame.Whole.Image.FileSize - (long)frame.Part.Image.FileSize;
                    if (delta <= _bestDelta)
                    {
                        if (_whole >= 0) _waiting[_whole].IsWhole = false;
                        frame.IsWhole = _undecided = true;
                        _whole = position;
                        _bestDelta = delta;
                        _flush = position;
                    }
                    else _undecided = false;
                    if (_sinceWhole >= _most)
                    {
                        _flush = position;
                        _sinceWhole = 0;
                        _whole = -1;
                        _bestDelta = Infinite;
                    }
                    if (!_undecided) _previousArea = frame.IsWhole ? whole : part;
                }
            }
            _current.AsSpan(0, _size).CopyTo(_previous);
            _first = false;
        }

        /// <summary>SetFrame(): codes the canvas in one of the two ways. False when it is the same as before.</summary>
        private bool Code(Candidates frame, bool whole)
        {
            bool dispose = false;
            Rect area = Area(_previous, whole);
            if (area.Width == 0)
            {
                if (!_first) return false;
                area = new(0, 0, 1, 1);
            }
            area = Even(area);
            if (!whole && !_undecided)
            {
                // Clearing the previous frame first may leave less to do.
                _previous.AsSpan(0, _size).CopyTo(_disposed);
                for (int y = 0; y < _previousArea.Height; y++) Row(_disposed, _previousArea, y).Clear();
                Rect other = Area(_disposed, whole);
                other = Even(other.Width == 0 ? new(0, 0, 1, 1) : other);
                if ((long)other.Width * other.Height < (long)area.Width * area.Height) (area, dispose) = (other, true);
            }

            uint[] before = dispose ? _disposed : _previous;
            CopyCurrent();
            bool blend = !whole && CanBlend(before, area);
            if (blend) _modified = _config.Lossless ? HideSame(before, area) : FlattenSimilar(before, area);
            for (int y = 0; y < area.Height; y++) Row(_canvas, area, y).CopyTo(_part.AsSpan(y * area.Width));
            Encoded encoded = Encode(_part, area.Width, area.Height, blend && !_config.Lossless ? _blended : _config);
            if (!_config.Lossless) _modified = true;
            // libwebp clears colours that nobody sees in the canvas itself, and does not restore them.
            else if (encoded.HasAlpha && !_config.Exact)
                for (int y = 0; y < area.Height; y++) foreach (ref uint p in Row(_canvas, area, y)) if (p < 0x1000000) p = 0;

            AnimationFrame result = new(encoded, area.X, area.Y, area.Width, area.Height, 0, blend, false);
            if (whole) frame.Whole = result;
            else
            {
                frame.Part = result;
                // How the previous frame ends is known now.
                Candidates last = _waiting[^2];
                if (_undecided) last.Part.Dispose = last.Whole.Dispose = dispose;
                else last.Chosen.Dispose = dispose;
            }
            _previousArea = area;
            return true;
        }

        private Span<uint> Row(uint[] canvas, Rect area, int y) => canvas.AsSpan((area.Y + y) * _width + area.X, area.Width);

        private static Rect Even(Rect r) => new(r.X & ~1, r.Y & ~1, r.Width + (r.X & 1), r.Height + (r.Y & 1));

        /// <summary>GetSubRects(): what differs from a canvas; for lossy coding, by more than a little.</summary>
        private Rect Area(uint[] before, bool whole)
        {
            Rect area = new(0, 0, _width, _height);
            if (whole && !_first) return area;
            area = Shrink(before, area, 0);
            if (_config.Lossless) return area;
            // The original goes on from the area it would code without loss, which it has moved to even places.
            if (area.Width == 0)
            {
                if (!_first && ReferenceEquals(before, _previous)) return area;
                area = new(0, 0, 1, 1);
            }
            return Shrink(before, Even(area), _difference);
        }

        /// <summary>MinimizeChangeRectangle(): columns from the left and the right, then rows.</summary>
        private Rect Shrink(uint[] before, Rect r, int allowed)
        {
            int left = r.X, right = r.X + r.Width, top = r.Y, bottom = r.Y + r.Height;
            while (left < right && SameColumn(left)) left++;
            while (left < right && SameColumn(right - 1)) right--;
            if (left == right) return default;
            while (top < bottom && SameRow(top)) top++;
            while (top < bottom && SameRow(bottom - 1)) bottom--;
            return top == bottom ? default : new(left, top, right - left, bottom - top);

            bool SameRow(int y)
            {
                ReadOnlySpan<uint> a = before.AsSpan(y * _width + left, right - left), b = _canvas.AsSpan(y * _width + left, right - left);
                int x = a.CommonPrefixLength(b);
                if (allowed == 0) return x == a.Length;
                for (; x < a.Length; x++) if (!Similar(a[x], b[x], allowed)) return false;
                return true;
            }

            bool SameColumn(int x)
            {
                for (int y = top, i = y * _width + x; y < bottom; y++, i += _width)
                    if (before[i] != _canvas[i] && (allowed == 0 || !Similar(before[i], _canvas[i], allowed))) return false;
                return true;
            }
        }

        /// <summary>PixelsAreSimilar()</summary>
        private static bool Similar(uint a, uint b, int allowed)
        {
            int alpha = (int)(b >> 24);
            if (a >> 24 != alpha) return false;
            allowed *= 255;
            return Math.Abs((int)(a >> 16 & 255) - (int)(b >> 16 & 255)) * alpha <= allowed && Math.Abs((int)(a >> 8 & 255) - (int)(b >> 8 & 255)) * alpha <= allowed
                && Math.Abs((int)(a & 255) - (int)(b & 255)) * alpha <= allowed;
        }

        /// <summary>Whether pixels that are not opaque stay as they are, so that transparent ones can mean "no change".</summary>
        private bool CanBlend(uint[] before, Rect area)
        {
            for (int y = 0; y < area.Height; y++)
            {
                ReadOnlySpan<uint> a = Row(before, area, y), b = Row(_canvas, area, y);
                if (b.IndexOfAnyExceptInRange(0xFF000000u, uint.MaxValue) < 0) continue;
                for (int x = 0; x < b.Length; x++)
                    if (b[x] < 0xFF000000 && a[x] != b[x] && (_config.Lossless || !Similar(a[x], b[x], _difference))) return false;
            }
            return true;
        }

        /// <summary>IncreaseTransparency()</summary>
        private bool HideSame(uint[] before, Rect area)
        {
            bool modified = false;
            for (int y = 0; y < area.Height; y++)
            {
                ReadOnlySpan<uint> a = Row(before, area, y);
                Span<uint> b = Row(_canvas, area, y);
                for (int x = 0; x < b.Length; x++)
                {
                    if (a[x] != b[x] || b[x] == 0) continue;
                    b[x] = 0;
                    modified = true;
                }
            }
            return modified;
        }

        /// <summary>FlattenSimilarBlocks(): blocks that hardly change become transparent with one colour.</summary>
        private bool FlattenSimilar(uint[] before, Rect area)
        {
            bool modified = false;
            int startY = area.Y + 8 & ~7, endY = area.Y + area.Height & ~7, startX = area.X + 8 & ~7, endX = area.X + area.Width & ~7;
            for (int top = startY; top < endY; top += 8)
                for (int left = startX; left < endX; left += 8)
                {
                    int red = 0, green = 0, blue = 0;
                    for (int i = 0; i < 64; i++)
                    {
                        int at = (top + (i >> 3)) * _width + left + (i & 7);
                        uint p = before[at];
                        if (p < 0xFF000000 || !Similar(p, _canvas[at], _difference)) goto Next;
                        red += (int)(p >> 16 & 255);
                        green += (int)(p >> 8 & 255);
                        blue += (int)(p & 255);
                    }
                    uint color = (uint)(red / 64 << 16 | green / 64 << 8 | blue / 64);
                    for (int y = 0; y < 8; y++) _canvas.AsSpan((top + y) * _width + left, 8).Fill(color);
                    modified = true;
                Next:;
                }
            return modified;
        }
    }

    /// <summary>
    /// WriteAnimatedWEBPImage(). Several images may well give a single frame; the result is null then if a still picture
    /// takes less space.
    /// </summary>
    private static List<AnimationFrame> EncodeAnimation(IReadOnlyList<Image> images, WebPConfig config, out int width, out int height, out bool still)
    {
        List<Image>? coalesced = null;
        try
        {
            if (NeedsCoalescing(images)) images = coalesced = Operators.ImageLayers.Coalesce(images);
            (width, height) = (images[0].Width, images[0].Height);
            if (width > MaxSize || height > MaxSize) throw new MagickException("width or height exceeds limit");
            using AnimationEncoder encoder = new(width, height, config);
            int before = 0;
            for (int i = 0; i < images.Count; i++)
            {
                uint[] frame = ToArgb(images[i]);
                try { encoder.Add(frame, before); }
                finally { ArrayPool<uint>.Shared.Return(frame); }
                before = Duration(images, i);
            }
            encoder.Finish(before);
            List<AnimationFrame> frames = encoder.Frames;
            still = false;
            if (frames.Count > 1) return frames;
            // MuxCleanup() drops the frame around a picture of full size.
            AnimationFrame only = frames[0];
            still = only.Width == width && only.Height == height;
            if (still) return frames;

            // OptimizeSingleFrame()
            byte[] bytes = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(4L * only.Width * only.Height));
            uint[] canvas = ArrayPool<uint>.Shared.Rent(width * height);
            try
            {
                using PooledBufferWriter file = new();
                WriteFile(file, [only with { X = 0, Y = 0 }], false, only.Width, only.Height, 0, null, null, null);
                Span<byte> pixels = bytes.AsSpan(0, 4 * only.Width * only.Height);
                if (!DecodeBytes(file.WrittenMemory, only.Width, only.Height, 4, pixels)) return frames;
                canvas.AsSpan(0, width * height).Clear();
                for (int y = 0; y < only.Height; y++) Pack(bytes.AsSpan(y * only.Width * 4), 4, canvas.AsSpan((only.Y + y) * width + only.X, only.Width));
                AnimationFrame whole = new(Encode(canvas, width, height, config), 0, 0, width, height, 0, false, false);
                using PooledBufferWriter one = new(), other = new();
                WriteFile(one, frames, true, width, height, 0, null, null, null);
                WriteFile(other, [whole], false, width, height, 0, null, null, null);
                if (other.WrittenCount >= one.WrittenCount) return frames;
                still = true;
                return [whole];
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
                ArrayPool<uint>.Shared.Return(canvas);
            }
        }
        finally { coalesced?.ForEach(static i => i.Dispose()); }
    }

    private static bool NeedsCoalescing(IReadOnlyList<Image> images)
    {
        Image first = images[0];
        for (int i = 1; i < images.Count; i++)
        {
            Image image = images[i];
            if (image.Width != first.Width || image.Height != first.Height || image.Attributes.Page.X != first.Attributes.Page.X
                || image.Attributes.Page.Y != first.Attributes.Page.Y || IsOverlay(images[i - 1], image)) return true;
        }
        return false;
    }

    /// <summary>IsOverlayFrame(): whether a frame needs what the previous one left.</summary>
    private static bool IsOverlay(Image previous, Image image)
    {
        ImageAttributes p = previous.Attributes, a = image.Attributes;
        if (p.Dispose == DisposeMethod.Previous) return true;
        if (p.Dispose != DisposeMethod.None && (p.Dispose != DisposeMethod.Undefined || a.Format != "GIF" || a.FileName != p.FileName)) return false;
        if (!image.HasAlpha) return false;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> s = previous.Row(y), t = image.Row(y);
            for (int x = 0; x < image.Width; x++)
                if ((!previous.HasAlpha || s[x * previous.Channels + previous.AlphaIndex] >= Quantum.Range / 2) && t[x * image.Channels + image.AlphaIndex] <= 0) return true;
        }
        return false;
    }

    private static int Duration(IReadOnlyList<Image> images, int i)
    {
        long duration = Milliseconds(images[i]);
        if (duration < 10)
        {
            duration = 100;
            if (images[i].Attributes.Delay == 0 && i > 0 && images[i - 1].Attributes.TicksPerSecond != 0 && Milliseconds(images[i - 1]) is >= 10 and var before) duration = before;
        }
        return (int)Math.Min(duration, int.MaxValue);

        static long Milliseconds(Image image) => image.Attributes.TicksPerSecond == 0 ? 0
            : (long)((double)image.Attributes.Delay * 1000 / image.Attributes.TicksPerSecond);
    }
}
