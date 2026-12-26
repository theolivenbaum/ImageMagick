using MagickSharp.Coders;
using MagickSharp.Operators.Drawing;

namespace MagickSharp.Operators;

/// <summary>Port of MontageImageList() (MagickCore/montage.c).</summary>
public static class Montage
{
    private const long MaxPixels = int.MaxValue / 8;

    /// <summary>Thumbnails of the images on one or more pages. The images themselves are not changed.</summary>
    public static List<Image> Create(IReadOnlyList<Image> images, MontageSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfZero(images.Count);
        List<Image> tiles = new(images.Count), pages = [];
        Image? texture = null;
        try
        {
            foreach (Image image in images) tiles.Add(Shrink(image, settings.Geometry));
            if (tiles.TrueForAll(t => t.Attributes.Scene != 0))
            {
                List<Image> sorted = [.. tiles.OrderBy(t => t.Attributes.Scene)];
                tiles = sorted;
            }
            if (settings.Texture is { } file)
            {
                try
                {
                    List<Image> read = ImageFile.ReadFile(file, settings.Drawing);
                    texture = read[0];
                    for (int i = 1; i < read.Count; i++) read[i].Dispose();
                }
                catch (Exception e) when (settings.Older && e is MagickException or IOException or UnauthorizedAccessException)
                {
                    // The program reports it and goes on without.
                    settings.Drawing.Session.Error(e.Message);
                }
            }
            Page page = new(tiles, settings, texture);
            for (int first = 0; first == 0 || first < tiles.Count; first += page.TilesPerPage) pages.Add(page.Build(first));
            return pages;
        }
        catch
        {
            foreach (Image p in pages) p.Dispose();
            throw;
        }
        finally
        {
            foreach (Image t in tiles) t.Dispose();
            texture?.Dispose();
        }
    }

    private static Image Shrink(Image image, string? geometry)
    {
        Image tile = image.Clone();
        try
        {
            tile.Attributes.Page = default;
            Rect size = new(0, 0, tile.Width, tile.Height);
            if (geometry is not null) Geometry.ParseMeta(geometry, ref size);
            Resize.Thumbnail(tile, size.Width, size.Height);
            return tile;
        }
        catch { tile.Dispose(); throw; }
    }

    /// <summary>TextureImage() on an image without alpha: <paramref name="texture"/> repeated from the top left.</summary>
    internal static void Tile(Image image, Image texture)
    {
        using Image tile = texture.Clone();
        ColorspaceTransform.Convert(tile, image.Colorspace);
        if (image.HasAlpha || tile.HasAlpha)
        {
            for (int y = 0; y < image.Height; y += tile.Height)
                for (int x = 0; x < image.Width; x += tile.Width) Compositor.Composite(image, tile, ComposeOperator.Over, true, x, y);
            return;
        }
        RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = tile.Row(y % tile.Height);
            for (Span<float> d = image.MutableRow(y); !d.IsEmpty; d = d[Math.Min(s.Length, d.Length)..]) s[..Math.Min(s.Length, d.Length)].CopyTo(d);
        });
    }

    /// <summary>The measures all pages share.</summary>
    private sealed class Page
    {
        private readonly List<Image> _tiles;
        private readonly MontageSettings _settings;
        private readonly Image? _texture;
        private readonly DrawInfo _text;
        private readonly string? _title;
        /// <summary>Tile size and the space around tiles.</summary>
        private readonly Rect _extent;
        private readonly Rect _origin;
        private readonly bool _concatenate;
        private readonly int _columns, _border, _outerBevel, _innerBevel, _titleHeight, _lines;
        private readonly Rect _frame;
        private readonly double _lineHeight;

        public int TilesPerPage { get; }

        private bool Framed => _settings.Frame is not null;
        private int ShadowHeight => _settings.Shadow ? 4 : 0;

        public Page(List<Image> tiles, MontageSettings settings, Image? texture)
        {
            (_tiles, _settings, _texture) = (tiles, settings, texture);
            Grid(settings.Tile, tiles.Count, out _origin, out _columns, out int rows);
            TilesPerPage = checked(_columns * rows);
            _extent = new(settings.BorderWidth, settings.BorderWidth, tiles[0].Width, tiles[0].Height);
            if (settings.Geometry is not null)
            {
                GeometryFlags flags = Geometry.ParseRect(settings.Geometry, ref _extent);
                _concatenate = (flags & (GeometryFlags.Width | GeometryFlags.Height)) == 0;
            }
            _border = settings.BorderWidth;
            if (settings.Frame is not null)
            {
                Rect frame = new(0, 0, _extent.Width, _extent.Height);
                GeometryFlags flags = Geometry.ParseMeta(settings.Frame + "!", ref frame);
                if ((flags & GeometryFlags.Height) == 0) frame.Height = frame.Width;
                _outerBevel = (flags & GeometryFlags.X) == 0 ? frame.Width / 2 - 1 : frame.X;
                _innerBevel = (flags & GeometryFlags.Y) == 0 ? _outerBevel : frame.Y;
                _frame = frame;
                _border = Math.Max(frame.Width, frame.Height);
            }
            foreach (Image t in tiles)
            {
                _extent.Width = Math.Max(_extent.Width, t.Width);
                _extent.Height = Math.Max(_extent.Height, t.Height);
                if (Label(t) is { } label) _lines = Math.Max(_lines, CountLines(label));
            }
            _text = BuiltinOperators.CreateDrawInfo(settings.Drawing);
            _text.Gravity = Gravity.Center;
            if (settings.Title is not null || _lines != 0)
            {
                TextMetrics m = AnnotatePainter.Measure(_text);
                _lineHeight = m.Ascent - m.Descent;
            }
            if (settings.Title is null) return;
            _title = PropertyText.Interpret(settings.Title, tiles[0], settings.Drawing, tiles);
            _titleHeight = (int)(2 * _lineHeight * CountLines(_title) + 2 * _extent.Y);
        }

        private static string? Label(Image image) => image.Attributes.Properties.GetValueOrDefault("label");

        /// <summary>MultilineCensus()</summary>
        private static int CountLines(string text) => text.AsSpan().Count('\n') + 1;

        /// <summary>GetMontageGeometry()</summary>
        private static void Grid(string? tile, int count, out Rect origin, out int columns, out int rows)
        {
            origin = default;
            if (tile is not null) Geometry.ParseRect(tile, ref origin);
            (columns, rows) = (origin.Width, origin.Height);
            if (columns == 0 && rows == 0) rows = Math.Max((int)Math.Sqrt(count), 1);
            if (rows == 0) rows = (int)Math.Ceiling((double)count / columns);
            else if (columns == 0) columns = (int)Math.Ceiling((double)count / rows);
        }

        private int Advance(int width) => width + 2 * (_extent.X + _border);

        /// <summary>From one row of tiles to the next, given where the current one starts.</summary>
        private int NextRow(int y, int height)
            => y + (int)(height + (_extent.Y + _border) * 2 + (LabelLine * _lines) + ShadowHeight);

        private double LabelLine => _lineHeight + 4;

        /// <summary>The page whose first tile has the given index.</summary>
        public Image Build(int first)
        {
            Image page = NewPage(first);
            try
            {
                if (_texture is not null) Tile(page, _texture);
                if (_title is not null) DrawTitle(page);
                int x = _origin.X + _extent.X, y = _origin.Y + _titleHeight + _extent.Y, highest = 0;
                for (int k = 0; k < TilesPerPage && first + k < _tiles.Count; k++)
                {
                    Image tile = _tiles[first + k];
                    int width = _concatenate ? tile.Width : _extent.Width;
                    highest = Math.Max(highest, tile.Height);
                    int height = _concatenate ? highest : _extent.Height;
                    Place(page, tile, x, y, width, height, highest);
                    x += Advance(width);
                    if (k + 1 != TilesPerPage && (k + 1) % _columns != 0) continue;
                    x = _extent.X;
                    y = NextRow(y, height);
                    highest = 0;
                }
                return page;
            }
            catch { page.Dispose(); throw; }
        }

        private Image NewPage(int first)
        {
            int x = _origin.X, y = _origin.Y + _titleHeight, highest = 0, width = 0, right = 0, bottom = 0;
            for (int k = 0; k < TilesPerPage; k++)
            {
                if (first + k < _tiles.Count)
                {
                    width = _concatenate ? _tiles[first + k].Width : _extent.Width;
                    highest = Math.Max(highest, _tiles[first + k].Height);
                }
                x = checked(x + Advance(width));
                right = Math.Max(right, x);
                if (k + 1 != TilesPerPage && (k + 1) % _columns != 0) continue;
                // Without any image left the rest of a page is empty rows of the same height.
                x = _origin.X;
                y = checked(NextRow(y, _concatenate ? highest : _extent.Height));
                bottom = Math.Max(bottom, y);
                highest = 0;
            }
            if (_settings.Shadow) right += 4;
            (right, bottom) = (Math.Max(right, 1), Math.Max(bottom, 1));
            if ((long)right * bottom > MaxPixels) throw new MagickException("montage page is too large");
            PixelColor background = _settings.Drawing.Background ?? PixelColor.FromBytes(255, 255, 255);
            using Image blank = new(1, 1);
            _settings.Drawing.ApplyTo(blank);
            Image page = Transform.NewBackground(blank, right, bottom, ref background);
            page.Attributes.Page = default;
            if (_settings.Drawing.Depth is > 0 and int depth) page.Attributes.Depth = depth;
            double tileHeight = _extent.Height + (_extent.Y + _border) * 2 + (LabelLine * _lines + ShadowHeight);
            page.Attributes.Montage = $"{Advance(_extent.Width)}x{CFormat.G(tileHeight, 17)}{CFormat.Signed(_origin.X)}{CFormat.Signed(_origin.Y + _titleHeight)}";
            page.Attributes.MontageDirectory = string.Concat(_tiles.Skip(first).Take(TilesPerPage).Select(t => t.Attributes.FileName + "\u00ff"));
            return page;
        }

        private void DrawTitle(Image page)
        {
            DrawInfo info = _text.Clone();
            info.PointSize *= 2.0;
            info.Text = "";
            TextMetrics m = AnnotatePainter.Measure(info);
            info.Text = _title;
            AnnotatePainter.Annotate(page, info, 0, _extent.Y + 4, (page.Width, (int)(m.Ascent - m.Descent + 0.5)));
        }

        /// <summary>Decorates one image and puts it in its tile, which starts at the given place without its border.</summary>
        private void Place(Image page, Image source, int left, int top, int width, int height, int highest)
        {
            using Image image = source.Clone();
            ImageAttributes a = image.Attributes;
            ComposeOperator compose = ComposeOperators.Parse(a.Compose);
            if (compose == ComposeOperator.Undefined) compose = ComposeOperator.Over;
            if (_border != 0)
            {
                (int w, int h) = Framed ? ((width - image.Width + 1) / 2, (height - image.Height + 1) / 2) : (_border, _border);
                Decorator.Border(image, w, h, compose);
                if (Framed && compose == ComposeOperator.DstOut) NegateAlpha(image);
            }
            Rect tile = new(0, 0, image.Width, image.Height);
            Gravity gravity = a.Gravity != Gravity.Undefined ? a.Gravity : _settings.Gravity;
            Geometry.AdjustForGravity(width, height, gravity, ref tile);
            int x = tile.X + _border, y = tile.Y + _border;
            string? label = Label(image);
            if (Framed && Math.Max(_innerBevel, _outerBevel) > 0)
            {
                int h = height + 2 * _frame.Height;
                if (label is not null) h += (int)(LabelLine * CountLines(label));
                Decorator.Frame(image, new(_frame.Width, _frame.Height, width + 2 * _frame.Width, h), _outerBevel, _innerBevel, compose);
                (x, y) = (0, 0);
            }
            if (a.Format.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return;
            if (_settings.Shadow)
            {
                using Image content = image.Clone();
                a.Background = new PixelColor(0, 0, 0, 0);
                Visual.Shadow(image, 30.0, 5.0, 5, 5);
                Compositor.Composite(image, content, ComposeOperator.Over, true, 0, 0);
                compose = ComposeOperator.Over;
            }
            Compositor.Composite(page, image, compose, true, left + x, top + y);
            if (label is null) return;
            DrawInfo info = _text.Clone();
            info.Text = label;
            int below = Framed ? top + height + _border + 4 : top + (_concatenate ? highest : _extent.Height) + _border + ShadowHeight;
            below += Framed ? Math.Max(_innerBevel, _outerBevel) : 0;
            // The size is written into a geometry string, where a negative width is taken for an offset and leaves the size of the page.
            int across = (Framed ? image.Width : width) - 2 * _border;
            (int, int)? area = across < 0 ? null : (across, (int)(LabelLine * CountLines(label) + 0.5));
            AnnotatePainter.Annotate(page, info, left + _border, below, area);
        }

        private static void NegateAlpha(Image image)
        {
            if (!image.HasAlpha) return;
            int ch = image.Channels, a = image.AlphaIndex;
            RowParallel.For(image.Height, image.Stride, y =>
            {
                Span<float> row = image.MutableRow(y);
                for (int i = a; i < row.Length; i += ch) row[i] = Quantum.Range - row[i];
            });
        }
    }
}
