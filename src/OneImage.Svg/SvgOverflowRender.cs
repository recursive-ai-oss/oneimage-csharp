using OneImage.Svg.Dom;
using OneImage.Svg.Render;
using OneImage.Svg.Xml;

namespace OneImage.Svg;

/// <summary>
/// Renders an SVG document whose outermost <c>svg</c> element may paint outside its viewport, for hosts that embed inline SVG and honour
/// CSS <c>overflow: visible</c> on it.
/// </summary>
/// <remarks>
/// <para>
/// Loading an <see cref="Image"/> always clips to the viewport and gives an image of the viewport's size. This type draws the same document
/// into any rectangle of the <b>output pixel space</b>: the space of the viewport drawn at a chosen size, with the viewport's top-left corner
/// at (0, 0) and the viewport covering 0..<c>targetWidth</c> x 0..<c>targetHeight</c>. A rectangle may reach into negative coordinates or
/// beyond the viewport's size. Pixels equal those of a whole render (and of an <see cref="Image"/> load drawn at the same size) wherever the
/// rectangle overlaps the viewport, however the rectangle is cut.
/// </para>
/// <para>
/// <b>Whether the root clips.</b> The root clips to its viewport unless its <c>overflow</c> property (presentation attribute, <c>style</c>
/// attribute or style sheet) is <c>visible</c> or <c>auto</c> (<c>inherit</c> takes the initial <c>visible</c>, as the root has no parent).
/// With nothing set it clips, as the user-agent style sheet of HTML does for embedded <c>svg</c>. <see cref="OverflowVisible"/> reports what the
/// document says, and the <c>forceVisible</c> parameters let the caller draw unclipped whatever it says. When the root clips, everything outside
/// the viewport is transparent and <see cref="GetPaintedBounds"/> is limited to the viewport. Nested <c>svg</c>, <c>symbol</c>, <c>marker</c>
/// and <c>pattern</c> elements follow their own <c>overflow</c> in every case.
/// </para>
/// <para>
/// The document is parsed and its render tree built once by <c>Load</c>; the instance is safe to use from several threads.
/// </para>
/// </remarks>
public sealed class SvgOverflowRender
{
    private const int MaxCoordinate = 1 << 24;

    private readonly SvgScene _scene;
    private readonly SvgFormat _format;
    private readonly ImageLimits _limits;
    private readonly Lazy<(bool Has, double X0, double Y0, double X1, double Y1)> _ink;

    private SvgOverflowRender(SvgScene scene, SvgFormat format, ImageLimits limits)
    {
        _scene = scene;
        _format = format;
        _limits = limits;
        _ink = new Lazy<(bool, double, double, double, double)>(() => MeasureInk(scene), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    // Boxes in the render tree are conservative (a miter-sized reach on every stroke). Plain shapes are measured from their real outline;
    // groups with a filter, mask or clip keep their box, which already says where the effect can reach.
    private static (bool, double, double, double, double) MeasureInk(SvgScene scene)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        var stack = new Stack<RNode>(scene.Nodes.Reverse());
        while (stack.Count > 0)
        {
            RNode n = stack.Pop();
            if (!(n.X0 <= n.X1 && n.Y0 <= n.Y1))
            {
                continue;
            }

            (double bx0, double by0, double bx1, double by1) = (n.X0, n.Y0, n.X1, n.Y1);
            if (n is RLayer { Filters: null, Mask: null, ClipPath: null } layer)
            {
                foreach (RNode child in layer.Children)
                {
                    stack.Push(child);
                }

                continue;
            }

            if (n is RPath p && TightBounds(p) is { } t)
            {
                bx0 = Math.Max(bx0, t.X0);
                by0 = Math.Max(by0, t.Y0);
                bx1 = Math.Min(bx1, t.X1);
                by1 = Math.Min(by1, t.Y1);
            }

            x0 = Math.Min(x0, bx0);
            y0 = Math.Min(y0, by0);
            x1 = Math.Max(x1, bx1);
            y1 = Math.Max(y1, by1);
        }

        bool has = x0 <= x1 && y0 <= y1 && !double.IsNaN(x0 + x1 + y0 + y1);
        return has ? (true, x0, y0, x1, y1) : default;
    }

    private const double AntialiasSlack = 0.5;

    private static (double X0, double Y0, double X1, double Y1)? TightBounds(RPath p)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        System.Numerics.Matrix3x2 m = p.Ctm.ToMatrix3x2();
        if (p.HasFill || p.FillPaint is not null)
        {
            System.Drawing.RectangleF f = p.Geometry.Transform(m).Bounds;
            (x0, y0, x1, y1) = (f.Left, f.Top, f.Right, f.Bottom);
        }

        if (p.HasStroke)
        {
            float tolerance = (float)Math.Clamp(OneImage.Drawing.Path.DefaultTolerance / Math.Max(p.Ctm.MaxScale, 1e-6), 1e-6, 1e6);
            System.Drawing.RectangleF s = p.StrokeOutline(tolerance).Transform(m).Bounds;
            x0 = Math.Min(x0, s.Left);
            y0 = Math.Min(y0, s.Top);
            x1 = Math.Max(x1, s.Right);
            y1 = Math.Max(y1, s.Bottom);
        }

        if (!(x0 <= x1 && y0 <= y1) || double.IsNaN(x0 + x1 + y0 + y1))
        {
            return null;
        }

        return (x0 - AntialiasSlack, y0 - AntialiasSlack, x1 + AntialiasSlack, y1 + AntialiasSlack);
    }

    /// <summary>Gets the width of the viewport in user units (CSS pixels) at the document's natural size.</summary>
    public double Width => _scene.Width;

    /// <summary>Gets the height of the viewport in user units (CSS pixels) at the document's natural size.</summary>
    public double Height => _scene.Height;

    /// <summary>Gets whether the root <c>svg</c> element's <c>overflow</c> is <c>visible</c> or <c>auto</c>, that is, whether the root paints outside its viewport without being forced to.</summary>
    public bool OverflowVisible => _scene.RootOverflowVisible;

    /// <summary>Parses a document and builds its render tree.</summary>
    /// <param name="svg">The document: SVG, or gzip-compressed SVG (<c>.svgz</c>).</param>
    /// <param name="format">The registration whose limits, languages and fonts apply; <see langword="null"/> uses <see cref="SvgFormat.Instance"/>.</param>
    /// <param name="limits">The image limits that bound gzip expansion, embedded images and output sizes; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The document, ready to render.</returns>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgOverflowRender Load(ReadOnlyMemory<byte> svg, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream(svg.ToArray());
        return Load(ms, format, limits, cancellationToken);
    }

    /// <summary>Reads a document from a stream, from its current position to its end; see <see cref="Load(ReadOnlyMemory{byte}, SvgFormat?, ImageLimits?, CancellationToken)"/>.</summary>
    /// <param name="source">The stream.</param>
    /// <param name="format">The registration whose limits, languages and fonts apply; <see langword="null"/> uses <see cref="SvgFormat.Instance"/>.</param>
    /// <param name="limits">The image limits; <see langword="null"/> uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The document, ready to render.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/>.</exception>
    /// <exception cref="ImageFormatException">The document is not well-formed SVG.</exception>
    /// <exception cref="ImageLimitException">The document exceeds a limit.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static SvgOverflowRender Load(Stream source, SvgFormat? format = null, ImageLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        format ??= SvgFormat.Instance;
        limits ??= ImageLimits.Default;
        SvgLimits svg = format.Limits;
        byte[] bytes = SvgSource.Read(source, svg, limits, 0, out _);
        XmlDocument xml = XmlParser.Parse(bytes, svg);
        SvgDocument doc = SvgDocument.Build(xml, svg);
        SvgScene scene = SceneBuilder.Build(doc, svg, cancellationToken, limits, format.Languages, format.Fonts);
        return new SvgOverflowRender(scene, format, limits);
    }

    /// <summary>Gets the area the document paints, in user units at the natural size, with the viewport's top-left corner at (0, 0).</summary>
    /// <param name="forceVisible">Treat the root's <c>overflow</c> as <c>visible</c> whatever the document says.</param>
    /// <returns>
    /// The union of the boxes of everything drawn: fills, strokes with their caps and joins (from the stroke outline), markers, text, images
    /// and filter regions, plus a slack of half a pixel for anti-aliased edges, so it can exceed the exact ink by that much. Groups with a
    /// filter, mask or clip-path contribute their conservative box (for filters, the filter region).
    /// Clipped content counts only where it survives the clip. When the root clips (not <paramref name="forceVisible"/> and not
    /// <see cref="OverflowVisible"/>) the result is cut to the viewport. An empty rectangle at the origin when nothing is painted.
    /// </returns>
    public SvgRect GetPaintedBounds(bool forceVisible = false)
    {
        (bool has, double x0, double y0, double x1, double y1) = _ink.Value;
        if (!has)
        {
            return new SvgRect(0, 0, 0, 0);
        }

        if (!forceVisible && !OverflowVisible)
        {
            x0 = Math.Max(x0, 0);
            y0 = Math.Max(y0, 0);
            x1 = Math.Min(x1, _scene.Width);
            y1 = Math.Min(y1, _scene.Height);
            if (x0 >= x1 || y0 >= y1)
            {
                return new SvgRect(0, 0, 0, 0);
            }
        }

        return new SvgRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Gets the whole-pixel rectangle that contains <see cref="GetPaintedBounds"/> when the viewport is drawn at a given size.</summary>
    /// <param name="targetWidth">The width in pixels the viewport is drawn at.</param>
    /// <param name="targetHeight">The height in pixels the viewport is drawn at.</param>
    /// <param name="forceVisible">Treat the root's <c>overflow</c> as <c>visible</c> whatever the document says.</param>
    /// <returns>
    /// A rectangle in output pixel space (so <see cref="ImageRect.X"/> and <see cref="ImageRect.Y"/> may be negative), rounded outward and
    /// limited to 2^24 pixels either side of the viewport; pass it to <see cref="Render"/> to draw all the ink. Empty when nothing is painted.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive.</exception>
    public ImageRect GetPaintedPixelBounds(int targetWidth, int targetHeight, bool forceVisible = false)
    {
        CheckTarget(targetWidth, targetHeight);
        SvgRect b = GetPaintedBounds(forceVisible);
        if (b.Width <= 0 || b.Height <= 0)
        {
            return new ImageRect(0, 0, 0, 0);
        }

        double sx = targetWidth / _scene.Width;
        double sy = targetHeight / _scene.Height;
        int x0 = Clamp(Math.Floor(b.X * sx));
        int y0 = Clamp(Math.Floor(b.Y * sy));
        int x1 = Clamp(Math.Ceiling(b.Right * sx));
        int y1 = Clamp(Math.Ceiling(b.Bottom * sy));
        return new ImageRect(x0, y0, Math.Max(x1 - x0, 0), Math.Max(y1 - y0, 0));
    }

    /// <summary>Draws a rectangle of the output pixel space.</summary>
    /// <param name="targetWidth">The width in pixels the viewport is drawn at (the document is scaled by <c>targetWidth / Width</c> horizontally).</param>
    /// <param name="targetHeight">The height in pixels the viewport is drawn at.</param>
    /// <param name="region">
    /// The rectangle to draw, with the viewport's top-left corner at (0, 0); it may extend outside 0..<paramref name="targetWidth"/> x
    /// 0..<paramref name="targetHeight"/> in any direction. Its width and height must be positive and within the image limits given to <c>Load</c>.
    /// </param>
    /// <param name="forceVisible">Draw unclipped even when the root's <c>overflow</c> says otherwise. Without it, an <c>overflow</c> other than <c>visible</c> or <c>auto</c> clips to the viewport and leaves everything outside it transparent.</param>
    /// <param name="cancellationToken">Cancels the render.</param>
    /// <returns>An 8-bit sRGB straight-alpha image of the region's size, transparent where nothing is drawn; its pixel (0, 0) is output pixel (<c>region.X</c>, <c>region.Y</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive.</exception>
    /// <exception cref="ImageLimitException">The region or the target exceeds the image limits given to <c>Load</c>.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Image Render(int targetWidth, int targetHeight, ImageRect region, bool forceVisible = false, CancellationToken cancellationToken = default)
    {
        CheckTarget(targetWidth, targetHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(region.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(region.Height);
        _limits.CheckFrame(targetWidth, targetHeight);
        _limits.CheckFrame(region.Width, region.Height);

        var pixels = new Rgba32[checked(region.Width * region.Height)];
        ImageRect draw = region;
        if (!forceVisible && !OverflowVisible)
        {
            draw = Intersect(region, new ImageRect(0, 0, targetWidth, targetHeight));
        }

        if (draw.Width > 0 && draw.Height > 0)
        {
            var sink = new CopySink(pixels, region.Width, draw.Width, draw.Height, draw.X - region.X, draw.Y - region.Y);
            SceneRenderer.Render(_scene, targetWidth, targetHeight, draw, sink, _format.Limits, cancellationToken);
        }

        return Image.FromPixels<Rgba32>(pixels, region.Width, region.Height);
    }

    private static ImageRect Intersect(ImageRect a, ImageRect b)
    {
        int x0 = Math.Max(a.X, b.X);
        int y0 = Math.Max(a.Y, b.Y);
        int x1 = (int)Math.Min((long)a.Right, b.Right);
        int y1 = (int)Math.Min((long)a.Bottom, b.Bottom);
        return x1 > x0 && y1 > y0 ? new ImageRect(x0, y0, x1 - x0, y1 - y0) : new ImageRect(0, 0, 0, 0);
    }

    private static int Clamp(double v) => (int)Math.Clamp(v, -MaxCoordinate, MaxCoordinate);

    private static void CheckTarget(int w, int h)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(w);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h);
    }

    /// <summary>Receives rows of a rectangle and places them in a larger pixel array at an offset.</summary>
    private sealed class CopySink : IRowSink
    {
        private readonly Rgba32[] _dest;
        private readonly int _destWidth;
        private readonly int _offsetX;
        private readonly int _offsetY;

        public CopySink(Rgba32[] dest, int destWidth, int width, int height, int offsetX, int offsetY)
        {
            _dest = dest;
            _destWidth = destWidth;
            Width = width;
            Height = height;
            _offsetX = offsetX;
            _offsetY = offsetY;
        }

        public int Width { get; }

        public int Height { get; }

        public PixelFormat Format => PixelFormat.Rgba8;

        public void WriteRows(int y, ReadOnlySpan<byte> rows, int rowCount)
        {
            if (y < 0 || y + rowCount > Height || rows.Length < rowCount * Width * 4)
            {
                throw new ImageOperationException("Rows lie outside the rectangle being rendered.");
            }

            for (int r = 0; r < rowCount; r++)
            {
                int d = ((_offsetY + y + r) * _destWidth) + _offsetX;
                ReadOnlySpan<byte> src = rows.Slice(r * Width * 4, Width * 4);
                for (int i = 0; i < Width; i++)
                {
                    _dest[d + i] = new Rgba32(src[i * 4], src[(i * 4) + 1], src[(i * 4) + 2], src[(i * 4) + 3]);
                }
            }
        }
    }
}
