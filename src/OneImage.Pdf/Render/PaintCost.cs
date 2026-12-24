using OneImage.Drawing;
using OnePdf;

namespace OneImage.Pdf.Render;

/// <summary>
/// Counts what drawing a page at one size asks the renderer to paint, from the display list alone and before anything is drawn, so
/// that it does not depend on which cells are asked for, in which order or how often. The unit is one painted pixel. Everything is
/// an estimate from bounding boxes; what matters is that work which repeats (the same place painted again, a long path looked at by
/// every cell, a layer per object, a pattern tile built for every cell) is added up. The count stops at the limit.
/// </summary>
internal static class PaintCost
{
    /// <summary>The least a page may paint, however small it is drawn.</summary>
    public const long Floor = 1L << 29;

    // A fixed charge for each thing drawn, for each path segment a cell looks at, and for a cell-sized layer.
    private const double PerShape = 256;
    private const double PerSegment = 4;
    private const double PerClipSegment = 1;
    private const double PerDash = 16;
    private const double PerLayer = CellRenderer.Cell * CellRenderer.Cell;

    /// <summary>Throws <see cref="ImageLimitException"/> when drawing the page at the given size would paint more than allowed.</summary>
    public static void Check(PageRender page, int width, int height, CancellationToken ct)
    {
        int passes = page.Limits.MaxPaintPasses;
        var meter = new Meter(page, Math.Max(Floor, (double)passes * width * height),
            $"Drawing the PDF page would paint more than {passes} times its {width} x {height} pixels (check shapes, images and patterns drawn over one another).", ct);
        PdfPageInfo info = page.Info;
        var view = new PdfMatrix(width / info.Width, 0, 0, height / info.Height, 0, 0);
        var walk = new Walk(meter, view, new Box(0, 0, width, height), 0, inCells: true);
        page.List.Replay(walk, new PdfBounds(-1.5 * info.Width / width, -1.5 * info.Height / height, info.Width * (1 + (1.5 / width)), info.Height * (1 + (1.5 / height))));
    }

    private readonly record struct Box(double X0, double Y0, double X1, double Y1)
    {
        public double Area => X1 > X0 && Y1 > Y0 ? (X1 - X0) * (Y1 - Y0) : 0;

        public Box Intersect(Box o) => new(Math.Max(X0, o.X0), Math.Max(Y0, o.Y0), Math.Min(X1, o.X1), Math.Min(Y1, o.Y1));

        public Box Include(double x, double y) => new(Math.Min(X0, x), Math.Min(Y0, y), Math.Max(X1, x), Math.Max(Y1, y));

        public static Box Nothing => new(double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);

        public static Box Of(in PdfBounds b, in PdfMatrix m)
        {
            PdfBounds t = m.TransformBounds(b);
            return new(Math.Min(t.Left, t.Right), Math.Min(t.Bottom, t.Top), Math.Max(t.Left, t.Right), Math.Max(t.Bottom, t.Top));
        }
    }

    private sealed class Meter(PageRender page, double allowed, string message, CancellationToken ct)
    {
        private double _total;
        private long _tilePixels;
        private int _calls;

        public PageRender Page => page;

        /// <summary>For each tile: what building it costs and whether the page's cache keeps it.</summary>
        public Dictionary<(PdfTilingPattern, long, long, long, long), (double Cost, bool Kept)> Tiles { get; } = new();

        public double Total => _total;

        public void Add(double cost)
        {
            if ((++_calls & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            _total += cost;
            if (!(_total <= allowed))
            {
                throw new ImageLimitException(message);
            }
        }

        public bool Keep(long pixels)
        {
            bool kept = _tilePixels <= page.Limits.MaxCachedPixels;
            if (kept)
            {
                _tilePixels += pixels;
            }

            return kept;
        }
    }

    /// <summary>Walks a display list: the page's, or the cell of a tiling pattern as drawn into its tile.</summary>
    private sealed class Walk(Meter meter, PdfMatrix view, Box viewport, int depth, bool inCells) : PdfDevice
    {
        private readonly List<(Box Box, double Segments, double Rows, double Cover)> _clips = [];
        private readonly Box _viewport = viewport;
        private Box _clip = viewport;
        private double _clipSegments;
        private double _clipRows;

        // What the clip in force covers, at most; its box may be far larger.
        private double _clipCover = double.MaxValue;
        private int _layers = depth;

        public override void FillPath(in PdfPath path, bool evenOdd, in PdfGraphicsState state)
        {
            (Box box, double rows, _, int segments, double covered) = Measure(path, state.Ctm.Then(view), fill: true);
            Box seen = box.Intersect(_clip);
            if (seen.Area > 0)
            {
                // Every tile to the right of an edge takes it into account.
                double columns = Math.Max(1, (seen.X1 - seen.X0) / CellRenderer.Cell);
                meter.Add(rows * Math.Max(1, columns / 2));
                Painted(Math.Min(seen.Area, covered), seen, segments, state.FillColor, state);
            }
        }

        public override void StrokePath(in PdfPath path, in PdfGraphicsState state)
        {
            PdfMatrix m = state.Ctm.Then(view);
            (Box box, double rows, double length, int segments, _) = Measure(path, m, fill: false);
            double scale = PathConvert.MeanScale(m);
            double width = Math.Max(state.LineWidth * scale, 1);
            if (!double.IsFinite(width))
            {
                return;
            }

            double reach = width * Math.Max(1, Math.Min(state.MiterLimit, 10)) / 2;
            Box seen = new Box(box.X0 - reach, box.Y0 - reach, box.X1 + reach, box.Y1 + reach).Intersect(_clip);
            if (!(seen.Area > 0))
            {
                return;
            }

            // Each dash is a little outline of its own.
            double period = 0;
            ReadOnlySpan<double> dash = state.Dash.Span;
            for (int i = 0; i < dash.Length && i < 1024; i++)
            {
                period += dash[i];
            }

            double dashes = period * scale >= 0.05 ? Math.Min(length / (period * scale) * dash.Length, 2_000_000) : 0;
            meter.Add((rows * 4) + (dashes * PerDash));

            // A long thin line paints far less than its box.
            Painted(Math.Min(seen.Area, length * (width + 1)), seen, segments * 2, state.StrokeColor, state);
        }

        public override void FillStrokePath(in PdfPath path, bool evenOdd, in PdfGraphicsState state)
        {
            FillPath(path, evenOdd, state);
            StrokePath(path, state);
        }

        public override void PushClip(in PdfPath path, bool evenOdd, in PdfGraphicsState state)
        {
            (Box box, double rows, _, int segments, double covered) = Measure(path, state.Ctm.Then(view), fill: true);
            _clips.Add((_clip, _clipSegments, _clipRows, _clipCover));
            _clip = box.Intersect(_clip);
            _clipCover = Math.Min(_clipCover, covered);

            // A rectangle stays a rectangle; any other outline is combined with the clip in force, in every cell.
            if (segments > 5)
            {
                _clipSegments += segments;
                _clipRows += rows;
                meter.Add(rows + (_clipSegments * PerClipSegment * Cells(_clip)));
            }
        }

        public override void PushTextClip(in PdfGraphicsState state) => _clips.Add((_clip, _clipSegments, _clipRows, _clipCover));

        public override void PopClip()
        {
            if (_clips.Count > 0)
            {
                (_clip, _clipSegments, _clipRows, _clipCover) = _clips[^1];
                _clips.RemoveAt(_clips.Count - 1);
            }
        }

        public override void ShowGlyphRun(in PdfGlyphRun run, in PdfGraphicsState state)
        {
            if (run.RenderMode == PdfTextRenderMode.Invisible)
            {
                return;
            }

            PdfMatrix total = state.Ctm.Then(view);
            var em = new PdfBounds(0, 0, 1, 1);
            Box union = Box.Nothing;
            double area = 0;
            int segments = 0;
            ReadOnlySpan<PdfGlyph> glyphs = run.Glyphs.Span;
            for (int i = 0; i < glyphs.Length; i++)
            {
                if (glyphs[i].Outline.IsEmpty)
                {
                    continue;
                }

                Box g = Box.Of(em, run.GlyphMatrix(i).Then(total)).Intersect(_clip);
                if (g.Area > 0)
                {
                    area += g.Area;
                    segments += glyphs[i].Outline.VerbBytes.Length;
                    union = union.Include(g.X0, g.Y0).Include(g.X1, g.Y1);
                }
            }

            if (area > 0)
            {
                Painted(area, union, segments, state.FillColor, state);
            }
        }

        public override void DrawImage(in PdfImage image, in PdfGraphicsState state)
        {
            PdfMatrix m = state.Ctm.Then(view);
            Box seen = Box.Of(new PdfBounds(0, 0, 1, 1), m).Intersect(_clip);
            if (seen.Area > 0)
            {
                Painted(Math.Min(seen.Area, Math.Abs(m.Determinant)), seen, 4, state.FillColor, state);
            }
        }

        public override void PaintShading(PdfShading shading, in PdfGraphicsState state)
        {
            if (_clip.Area > 0)
            {
                double area = Math.Min(_clip.Area, _clipCover);
                Shade(shading, state.Ctm.Then(view), _clip, area);
                Painted(area, _clip, 4, null, state);
            }
        }

        public override void BeginGroup(in PdfGroupInfo group, in PdfGraphicsState state)
        {
            // The same test as the renderer's: a group that changes nothing is painted straight onto its parent.
            if (!group.Isolated && !group.Knockout && state.FillAlpha >= 1 && state.BlendMode is null or "Normal" or "Compatible" && state.SoftMaskId == 0)
            {
                meter.Add(PerShape);
                return;
            }

            Box seen = Box.Of(group.Bounds, state.Ctm.Then(view)).Intersect(_clip);
            Layer(seen);
        }

        public override void BeginSoftMask(in PdfSoftMaskInfo mask, in PdfGraphicsState state) =>
            Layer(Box.Of(mask.Bounds, state.Ctm.Then(view)).Intersect(_viewport));

        // A cell-sized layer is made and composited in every cell the content reaches.
        private void Layer(Box seen) => meter.Add((Cells(seen) * PerLayer) + (seen.Area * 2));

        private double Cells(Box box) => !inCells || !(box.Area > 0) ? 1 :
            (Math.Floor((box.X1 - 1e-6) / CellRenderer.Cell) - Math.Floor(box.X0 / CellRenderer.Cell) + 1) *
            (Math.Floor((box.Y1 - 1e-6) / CellRenderer.Cell) - Math.Floor(box.Y0 / CellRenderer.Cell) + 1);

        private void Painted(double area, Box seen, int segments, PdfColor? color, in PdfGraphicsState state)
        {
            // Every cell the shape reaches converts the whole path, and the clip with it.
            double cells = Cells(seen);
            area = Math.Min(area, _clipCover);
            double cost = area + PerShape + (((segments * PerSegment) + (_clipSegments * PerClipSegment)) * cells);
            if (state.SoftMaskId != 0)
            {
                cost += (cells * PerLayer) + area;
            }

            if (_clipRows > 0)
            {
                // Each cell draws the clip's edges again: those crossing its rows, in it or to its left.
                double tall = Math.Min(1, (seen.Y1 - seen.Y0 + CellRenderer.Cell) / Math.Max(_clip.Y1 - _clip.Y0, 1));
                cost += _clipRows * tall * Math.Max(1, (seen.X1 - seen.X0) / CellRenderer.Cell / 2);
            }

            meter.Add(cost);
            if (color?.Pattern is PdfShadingPattern sp)
            {
                Shade(sp.Shading, sp.Matrix.Then(view), seen, area);
            }
            else if (color?.Pattern is PdfTilingPattern tp)
            {
                Tile(tp, seen);
            }
        }

        // What a shading costs beyond the pixels it covers.
        private void Shade(PdfShading shading, in PdfMatrix toDevice, Box seen, double area)
        {
            double cells = Cells(seen);
            if (shading.ShadingType == 1)
            {
                // The function is evaluated at every pixel.
                meter.Add(area * (8 + Math.Max(0, meter.Page.ShadingOperations(shading))));
            }
            else if (shading.ShadingType >= 4 && shading.Mesh is { } mesh)
            {
                // Each cell converts the vertices, looks at every triangle and draws those it meets.
                meter.Add(cells * (PerLayer + (mesh.VertexCount * PerSegment) + (mesh.TriangleCount * PerSegment)));
                ReadOnlySpan<double> verts = mesh.Vertices.Span;
                ReadOnlySpan<int> triangles = mesh.Triangles.Span;
                int stride = mesh.VertexStride;
                Span<double> corners = stackalloc double[6];
                for (int t = 0; t + 2 < triangles.Length && stride >= 2; t += 3)
                {
                    Box box = Box.Nothing;
                    corners.Clear();
                    for (int k = 0; k < 3; k++)
                    {
                        long at = (long)triangles[t + k] * stride;
                        if (at >= 0 && at + 1 < verts.Length)
                        {
                            (double x, double y) = toDevice.Transform(verts[(int)at], verts[(int)at + 1]);
                            box = box.Include(x, y);
                            (corners[2 * k], corners[(2 * k) + 1]) = (x, y);
                        }
                    }

                    double twice = ((corners[2] - corners[0]) * (corners[5] - corners[1])) - ((corners[4] - corners[0]) * (corners[3] - corners[1]));
                    double covered = Math.Min(box.Intersect(seen).Area, Math.Abs(twice) / 2);
                    if (covered > 0)
                    {
                        meter.Add(covered);
                    }
                }
            }
        }

        // A tile is built once and reused; past the cache budget it is built again by every cell that paints with it.
        private void Tile(PdfTilingPattern pattern, Box seen)
        {
            PdfMatrix t = pattern.Matrix.Then(view);
            double xs = Math.Abs(pattern.XStep), ys = Math.Abs(pattern.YStep);
            double sx = Math.Sqrt((t.A * t.A) + (t.B * t.B)), sy = Math.Sqrt((t.C * t.C) + (t.D * t.D));
            if (pattern.Cell is null || !t.IsFinite || !(xs > 1e-9 && ys > 1e-9 && sx > 1e-9 && sy > 1e-9) || !double.IsFinite(xs + ys + sx + sy))
            {
                return;
            }

            var key = (pattern, Q(t.A), Q(t.B), Q(t.C), Q(t.D));
            if (meter.Tiles.TryGetValue(key, out var known))
            {
                if (!known.Kept)
                {
                    meter.Add(known.Cost * Cells(seen));
                }

                return;
            }

            int max = meter.Page.Limits.MaxPatternTileSide;
            int tw = (int)Math.Clamp(Math.Ceiling(xs * sx), 1, max), th = (int)Math.Clamp(Math.Ceiling(ys * sy), 1, max);

            // A pattern met again inside itself costs nothing more: the renderer stops it at the nesting limit.
            meter.Tiles[key] = (0, true);
            double before = meter.Total;
            meter.Add((double)tw * th);
            if (_layers < meter.Page.Limits.MaxNesting)
            {
                var cellView = new PdfMatrix(tw / xs, 0, 0, th / ys, 0, 0);
                Box box = Box.Of(pattern.BBox, cellView);

                // The renderer draws no more than this many copies of the cell into a tile.
                double copies = Math.Max(1, Math.Ceiling((box.X1 - box.X0) / tw)) * Math.Max(1, Math.Ceiling((box.Y1 - box.Y0) / th));
                if (copies > meter.Page.Limits.MaxPatternCopies)
                {
                    double shrink = Math.Sqrt(meter.Page.Limits.MaxPatternCopies / copies);
                    box = new Box(box.X0, box.Y0, box.X0 + ((box.X1 - box.X0) * shrink), box.Y0 + ((box.Y1 - box.Y0) * shrink));
                }

                var walk = new Walk(meter, cellView, box, _layers + 1, inCells: false);
                pattern.Cell.Replay(walk, pattern.BBox);
            }

            double cost = meter.Total - before;
            bool kept = meter.Keep((long)tw * th);
            meter.Tiles[key] = (cost, kept);
            if (!kept)
            {
                meter.Add(cost * (Cells(seen) - 1));
            }
        }

        private static long Q(double v) => (long)Math.Clamp(Math.Round(v * 65536), -4e18, 4e18);

        // The box of a path in device pixels, the pixel rows its edges cross, its length, its segment count and, for a fill, what it
        // covers at most.
        private (Box Box, double Rows, double Length, int Segments, double Covered) Measure(in PdfPath path, in PdfMatrix m, bool fill)
        {
            ReadOnlySpan<double> points = path.Points.Span;
            ReadOnlySpan<byte> verbs = path.VerbBytes.Span;
            double[] device = System.Buffers.ArrayPool<double>.Shared.Rent(Math.Max(points.Length, 2));
            Box box = Box.Nothing;
            double rows = 0, length = 0, x = 0, y = 0;
            for (int i = 0; i + 1 < points.Length; i += 2)
            {
                (double nx, double ny) = m.Transform(points[i], points[i + 1]);
                (device[i], device[i + 1]) = (nx, ny);
                box = box.Include(nx, ny);
                if (i > 0)
                {
                    double top = Math.Clamp(Math.Min(y, ny), _viewport.Y0, _viewport.Y1), bottom = Math.Clamp(Math.Max(y, ny), _viewport.Y0, _viewport.Y1);
                    rows += bottom - top;
                    length += Math.Abs(nx - x) + Math.Abs(ny - y);
                }

                (x, y) = (nx, ny);
            }

            // Each subpath is filled as its own contour.
            double covered = 0;
            int from = 0, at = 0;
            for (int i = 0; fill && i < verbs.Length; i++)
            {
                if ((PdfPathVerb)verbs[i] == PdfPathVerb.Move)
                {
                    covered += PathWork.Covered(device.AsSpan(from, at - from), _viewport.X1, _viewport.Y1);
                    from = at;
                }

                at = Math.Min(points.Length & ~1, at + ((PdfPathVerb)verbs[i] switch { PdfPathVerb.Move or PdfPathVerb.Line => 2, PdfPathVerb.Curve => 6, _ => 0 }));
            }

            covered += fill ? PathWork.Covered(device.AsSpan(from, at - from), _viewport.X1, _viewport.Y1) : 0;
            System.Buffers.ArrayPool<double>.Shared.Return(device);
            return (box, double.IsFinite(rows) ? rows : 0, double.IsFinite(length) ? length : 0, verbs.Length, covered);
        }
    }
}
