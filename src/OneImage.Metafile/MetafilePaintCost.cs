using System.Numerics;
using OneImage.Drawing;

namespace OneImage.Metafile;

/// <summary>
/// Adds up what drawing a command stream once at a given size asks the renderer to paint, from the commands alone and before anything is
/// drawn, so that it does not depend on which tiles are drawn, in which order or how often. The unit is about one painted pixel: the
/// pixels of each shape's box inside the picture and the clip, the edge rows of its path, the pixels of a bitmap it reads, and a fixed
/// charge for each thing drawn.
/// </summary>
internal sealed class MetafilePaintCost : DrawingCommandVisitor
{
    /// <summary>The least painting allowed whatever the picture's size, so that small pictures with ordinary content are never refused.</summary>
    public const long Floor = 1L << 29;

    private const double PerShape = 256;

    // What a segment of an outline costs a boolean operation, in painted pixels.
    private const double PerClipSegment = 64;

    // Laying a glyph out again for a tile it does not show in costs about this many painted pixels.
    private const double PerGlyphPerTile = 48;
    private bool? _clipsMove;
    private MetafileDocument? _document;

    private readonly Matrix3x2 _out;
    private readonly Box _view;
    private readonly FontResolver _fonts;
    private readonly double _allowed;
    private readonly MetafileLimits _limits;
    private readonly int _width;
    private readonly int _height;
    private readonly CancellationToken _ct;
    private readonly Stack<(Matrix3x2 Ctm, Clip Clip)> _stack = new();
    private Matrix3x2 _ctm = Matrix3x2.Identity;
    private Clip _clip;
    private readonly HashSet<object> _keptSources = [];
    private long _keptPixels;

    private MetafilePaintCost(Matrix3x2 output, int width, int height, FontResolver fonts, MetafileLimits limits, CancellationToken ct)
    {
        _out = output;
        _width = width;
        _height = height;
        _view = new Box(0, 0, width, height);
        _fonts = fonts;
        _limits = limits;
        _allowed = Math.Max(Floor, (double)limits.MaxPaintPasses * width * height);
        _ct = ct;
        _clip = new Clip(_view, 0, false, 0, double.MaxValue);
    }

    /// <summary>Gets the painting added up so far.</summary>
    public double Total { get; private set; }

    private Matrix3x2 Xf => _ctm * _out;

    // Work that is not skipped for tiles it does not reach is done once for every tile.
    private double Tiles => Math.Max(1, (double)_width * _height / (128 * 128));

    /// <summary>Throws <see cref="ImageLimitException"/> when drawing the document at this size would paint more than the limit allows.</summary>
    public static double Check(MetafileDocument doc, Matrix3x2 output, int width, int height, FontResolver fonts, MetafileLimits limits, CancellationToken ct)
    {
        var cost = new MetafilePaintCost(output, width, height, fonts, limits, ct) { _document = doc };
        doc.Play(cost);
        return cost.Total;
    }

    private void Charge(double amount)
    {
        _ct.ThrowIfCancellationRequested();
        if (double.IsNaN(amount))
        {
            return;
        }

        Total += amount;
        if (Total > _allowed)
        {
            throw new ImageLimitException($"Drawing the metafile would paint more than {_limits.MaxPaintPasses} times its {_width} x {_height} pixels (MetafileLimits.MaxPaintPasses).");
        }
    }

    // ---- state ---------------------------------------------------------------------------------------------------------

    public override void VisitSaveState(SaveStateCommand command) => _stack.Push((_ctm, _clip));

    public override void VisitRestoreState(RestoreStateCommand command)
    {
        if (_stack.Count > 0)
        {
            (_ctm, _clip) = _stack.Pop();
        }
    }

    public override void VisitSetTransform(SetTransformCommand command) => _ctm = command.Transform;

    public override void VisitClip(ClipCommand command)
    {
        if (command.Mode == ClipMode.Reset)
        {
            _clip = new Clip(_view, 0, false, 0, double.MaxValue);
            return;
        }

        MetafilePath path = command.Path ?? MetafilePath.Empty;
        Matrix3x2 m = _out;
        Box box = BoxOf(path, m).Intersect(_view);
        OneImage.Drawing.Path outline = path.ToDrawingPath();
        double work = PathWork.Estimate(outline, m, _height);
        double cover = PathWork.Covered(outline, m, _width, _height);
        bool rectangle = IsRectangle(path, m);
        bool first = _clip.Work == 0;
        bool had = !first;
        double segments = path.Verbs.Count;
        double total = _clip.Segments + segments;
        _clip = command.Mode switch
        {
            ClipMode.Replace => new Clip(box, work, rectangle, segments, cover),
            // Two rectangles intersect to a rectangle, however many times it is done.
            ClipMode.Intersect when rectangle && (first || _clip.IsRectangle) => new Clip(_clip.Box.Intersect(box), work, true, segments, Math.Min(_clip.Cover, cover)),
            ClipMode.Intersect => new Clip(_clip.Box.Intersect(box), _clip.Work + work, false, total, Math.Min(_clip.Cover, cover)),
            ClipMode.Union => first ? _clip : new Clip(_clip.Box.Union(box), _clip.Work + work, false, total, _clip.Cover + cover),
            // Exclude and xor: what remains is not known from the two areas.
            _ => new Clip(_clip.Box, _clip.Work + work, false, total, double.MaxValue),
        };

        // Every tile moves the outline into place. Outlines are combined only when there is a clip already (two rectangles cost next to
        // nothing), and an intersection only in the tiles the new outline reaches.
        double combine = 0;
        if (had && !_clip.IsRectangle)
        {
            _clipsMove ??= _document!.Commands.Any(static c => c is OffsetClipCommand);
            double tiles = command.Mode == ClipMode.Intersect && !_clipsMove.Value ? Math.Min(Tiles, 1 + (box.Area / (128 * 128))) : Tiles;
            combine = (PerShape + (PerClipSegment * _clip.Segments)) * tiles;
        }

        Charge(PerShape + (segments * Tiles) + combine);
    }

    public override void VisitOffsetClip(OffsetClipCommand command)
    {
        if (_clip.Work > 0)
        {
            Vector2 d = Vector2.TransformNormal(command.Delta, _out);
            Box b = _clip.Box;
            _clip = _clip with { Cover = double.MaxValue, Box = new Box(b.X0 + d.X, b.Y0 + d.Y, b.X1 + d.X, b.Y1 + d.Y).Intersect(_view) };
            Charge(PerShape + _clip.Work);
        }
    }

    // ---- shapes --------------------------------------------------------------------------------------------------------

    // One shape: its box as seen through the clip, weighted by what a pixel of its brush costs, and the clip's edges under it.
    private void Shape(Box box, double rows, double pixelWeight = 1, double covered = double.MaxValue)
    {
        Box seen = box.Intersect(_clip.Box);
        double clipRows = _clip.Work > 0 ? _clip.Work * Math.Min(1, (seen.Height + 1) / (_clip.Box.Height + 1)) : 0;
        Charge(PerShape + rows + clipRows + (Math.Min(seen.Area, Math.Min(covered, _clip.Cover)) * pixelWeight));
    }

    // Building a brush costs what it copies; a gradient over a boundary also looks through the boundary for every pixel.
    private double Brush(BrushSpec? brush, Box box)
    {
        switch (brush)
        {
            case PatternBrushSpec p:
                Charge((double)p.Bitmap.Width * p.Bitmap.Height);
                break;
            case TextureBrushSpec t:
                // A texture is copied again for every tile it is painted on.
                Charge(Math.Max(1, box.Area / (128 * 128)) * t.Image.Width * t.Image.Height * (t.Wrap == EdgeWrap.TileFlipXY ? 4 : t.Wrap is EdgeWrap.TileFlipX or EdgeWrap.TileFlipY ? 2 : 1));
                break;
            case LinearGradientBrushSpec l:
                Charge(l.Stops.Count);
                break;
            case PathGradientBrushSpec g:
                Charge(g.Boundary.Count * 16.0);
                return 1 + (g.Boundary.Count / 16.0);
        }

        return 1;
    }

    public override void VisitFillPath(FillPathCommand command)
    {
        if (!MetafileRenderer.IsInvertible(Xf) || command.Path.IsEmpty || command.Mix == MixMode.Nop)
        {
            return;
        }

        Box box = BoxOf(command.Path, Xf).Intersect(_view);
        if (!(box.Area > 0))
        {
            Charge(PerShape);
            return;
        }

        OneImage.Drawing.Path outline = command.Path.ToDrawingPath();
        double rows = PathWork.Estimate(outline, Xf, _height);

        // What the shape covers, not its box: a map or a plot is full of long thin shapes.
        double covered = Math.Min(box.Area, PathWork.Covered(outline, Xf, _width, _height));
        double weight = Brush(command.Brush, box);
        if (command.Mix != MixMode.CopyPen && command.Brush is SolidBrushSpec)
        {
            Charge(2 * box.Area);
        }

        Shape(box, rows, weight, covered);
    }

    public override void VisitStrokePath(StrokePathCommand command)
    {
        Matrix3x2 xf = Xf;
        if (!MetafileRenderer.IsInvertible(xf) || command.Path.IsEmpty || command.Mix == MixMode.Nop)
        {
            return;
        }

        PenSpec pen = command.Pen;
        double scale = Math.Sqrt(Math.Abs(((double)xf.M11 * xf.M22) - ((double)xf.M12 * xf.M21)));
        bool cosmetic = pen.IsCosmetic || scale <= 0;
        double width = cosmetic ? 1 : Math.Min(Math.Max(double.IsNaN(pen.Width) ? 0 : pen.Width, 1 / scale), Pen.MaxWidth);
        double device = cosmetic ? 1 : width * scale;
        Box box = BoxOf(command.Path, xf).Grow(Math.Min(device, 1e9) + 1).Intersect(_view);
        if (!(box.Area > 0))
        {
            Charge(PerShape);
            return;
        }

        float[]? dashes = pen.Dashes is { Count: > 0 } d ? [.. d.Take(Pen.MaxDashEntries).Select(v => (float)Math.Clamp(double.IsNaN(v) ? 1 : v, 1e-3, Pen.MaxWidth))] : null;
        MetafilePath outline = cosmetic ? command.Path.Transform(xf) : command.Path;
        double rows = PathWork.Estimate(outline.ToDrawingPath(), cosmetic ? Matrix3x2.Identity : xf, _height, (float)width, dashes);

        // A long thin line paints far less than its box.
        double covered = Math.Min(box.Area, Length(command.Path, xf) * (device + 1));
        double weight = Brush(pen.Brush, box);
        int passes = pen.GapColor is not null && pen.Dashes is not null ? 2 : 1;
        if (command.Mix != MixMode.CopyPen && pen.Brush is null)
        {
            Charge(2 * box.Area);
        }

        Box seen = box.Intersect(_clip.Box);
        Charge((passes * (PerShape + rows + (Math.Min(covered, Math.Min(seen.Area, _clip.Cover)) * weight))) + (_clip.Work * Math.Min(1, (seen.Height + 1) / (_clip.Box.Height + 1))));
    }

    public override void VisitBlit(BlitCommand command)
    {
        if (!MetafileRenderer.IsInvertible(Xf))
        {
            return;
        }

        Vector2 br = command.DestTopRight + command.DestBottomLeft - command.DestTopLeft;
        Box box = BoxOf([command.DestTopLeft, command.DestTopRight, br, command.DestBottomLeft], Xf).Intersect(_view);
        if (!(box.Area > 0))
        {
            Charge(PerShape);
            return;
        }

        if (command.Bitmap is { } dib)
        {
            double w = Math.Clamp(Math.Ceiling(command.Source.Right) - Math.Floor(command.Source.Left), 0, dib.Width);
            double h = Math.Clamp(Math.Ceiling(command.Source.Bottom) - Math.Floor(command.Source.Top), 0, dib.Height);
            Source((dib, command.Source), w * h, box);
        }

        double weight = Brush(command.Brush, box);

        // Raster operations that combine the layers pixel by pixel.
        if (command.Kind != BlitKind.AlphaBlend && command.Kind != BlitKind.TransparentColor && command.Rop is not (0x00CC0020 or 0x00F00021 or 0x42 or 0x00FF0062))
        {
            Charge(2 * box.Area);
        }

        Shape(box, 0, weight);
    }

    public override void VisitDrawImage(DrawImageCommand command)
    {
        RectD s = command.Source.Normalized;
        if (!MetafileRenderer.IsInvertible(Xf) || s.Width <= 0 || s.Height <= 0)
        {
            return;
        }

        double cw = Math.Ceiling(s.Right) - Math.Floor(s.Left), ch = Math.Ceiling(s.Bottom) - Math.Floor(s.Top);
        if (!(cw > 0) || !(ch > 0) || cw * ch > 1L << 26)
        {
            return;
        }

        Vector2 br = command.DestTopRight + command.DestBottomLeft - command.DestTopLeft;
        Box box = BoxOf([command.DestTopLeft, command.DestTopRight, br, command.DestBottomLeft], Xf).Intersect(_view);
        if (!(box.Area > 0))
        {
            Charge(PerShape);
            return;
        }

        Source((command.Image, command.Source), cw * ch, box);
        Shape(box, 0);
    }

    // Reading a picture's source. A large one is kept between tiles while there is room; one that does not fit is built for every tile.
    private void Source(object key, double pixels, Box box)
    {
        if (pixels > SourceCache.LargePixels && !_keptSources.Contains(key))
        {
            if (_keptPixels + pixels <= SourceCache.Capacity)
            {
                _keptPixels += (long)pixels;
                _keptSources.Add(key);
            }
            else
            {
                pixels *= Math.Max(1, box.Area / (128 * 128));
            }
        }

        Charge(pixels);
    }

    public override void VisitGradientFill(GradientFillCommand command)
    {
        Matrix3x2 xf = Xf;
        if (!MetafileRenderer.IsInvertible(xf))
        {
            return;
        }

        int step = command.Mode == GradientMode.Triangle ? 3 : 2;
        for (int i = 0; i + step - 1 < command.Indices.Count; i += step)
        {
            Vector2 a = command.Vertices[command.Indices[i]].Position, b = command.Vertices[command.Indices[i + 1]].Position;
            Span<Vector2> corners = step == 3
                ? [a, b, command.Vertices[command.Indices[i + 2]].Position]
                : [a, b, new Vector2(a.X, b.Y), new Vector2(b.X, a.Y)];
            Box box = BoxOf(corners, xf).Intersect(_view);
            Shape(box, 4 * box.Height);
        }
    }

    public override void VisitClear(ClearCommand command) => Shape(_view, 0);

    // ---- text ----------------------------------------------------------------------------------------------------------

    public override void VisitDrawText(DrawTextCommand command)
    {
        Matrix3x2 xf = Xf;
        if (!MetafileRenderer.IsInvertible(xf))
        {
            return;
        }

        if (command.OpaqueRectangle is { } r)
        {
            RectD n = r.Normalized;
            Shape(BoxOf([new((float)n.Left, (float)n.Top), new((float)n.Right, (float)n.Top), new((float)n.Right, (float)n.Bottom), new((float)n.Left, (float)n.Bottom)], xf).Intersect(_view), 0);
        }

        // A text record is one horizontal run filled in one go, so it paints no more than a band across the picture.
        Glyphs(command.Text.Length, command.Font, xf, 1, run: true);
    }

    public override void VisitDrawString(DrawStringCommand command)
    {
        Matrix3x2 xf = Xf;
        if (!MetafileRenderer.IsInvertible(xf) || command.Text.Length == 0)
        {
            return;
        }

        Glyphs(command.Text.Length, command.Font, xf, Brush(command.Brush, _view));
    }

    public override void VisitDrawGlyphs(DrawGlyphsCommand command)
    {
        Matrix3x2 xf = (command.Transform ?? Matrix3x2.Identity) * Xf;
        if (!MetafileRenderer.IsInvertible(Xf) || command.Text.Length == 0)
        {
            return;
        }

        Glyphs(command.Text.Length, command.Font, xf, Brush(command.Brush, _view));
    }

    private void Glyphs(int count, FontSpec font, Matrix3x2 xf, double pixelWeight, bool run = false)
    {
        if (count == 0)
        {
            return;
        }

        double em = _fonts.EmSize(font);
        double emX = em * Math.Sqrt(((double)xf.M11 * xf.M11) + ((double)xf.M12 * xf.M12));
        double emY = em * Math.Sqrt(((double)xf.M21 * xf.M21) + ((double)xf.M22 * xf.M22));

        // A glyph covers about half of its em square and its outline has a few edges over its height.
        double area = Math.Min(emX * emY / 2, _clip.Box.Area);
        double rows = 4 * Math.Min(emY, _height);
        double painted = count * area;
        if (run)
        {
            painted = Math.Min(painted, Math.Min(_clip.Box.Area, 3 * Math.Max(emX, emY) * ((double)_width + _height)));
        }

        Charge((count * (PerShape + (PerGlyphPerTile * Tiles) + rows)) + (painted * pixelWeight));
        Charge(_clip.Work);
    }

    // ---- geometry ------------------------------------------------------------------------------------------------------

    private static double Length(MetafilePath path, Matrix3x2 m)
    {
        IReadOnlyList<Vector2> points = path.Points;
        double length = 0;
        Vector2 at = default, start = default;
        int p = 0;
        foreach (PathVerb verb in path.Verbs)
        {
            if (verb == PathVerb.MoveTo)
            {
                at = start = Vector2.Transform(points[p++], m);
                continue;
            }

            int n = verb == PathVerb.CubicTo ? 3 : verb == PathVerb.LineTo ? 1 : 0;
            if (n == 0)
            {
                length += Vector2.Distance(at, start);
                at = start;
                continue;
            }

            for (int i = 0; i < n; i++)
            {
                Vector2 to = Vector2.Transform(points[p++], m);
                length += Vector2.Distance(at, to);
                at = to;
            }
        }

        return length;
    }

    private static bool IsRectangle(MetafilePath path, Matrix3x2 m)
    {
        IReadOnlyList<Vector2> points = path.Points;
        if (m.M12 != 0 || m.M21 != 0 || points.Count is < 4 or > 5)
        {
            return false;
        }

        foreach (PathVerb verb in path.Verbs)
        {
            if (verb == PathVerb.CubicTo)
            {
                return false;
            }
        }

        for (int i = 0; i < points.Count; i++)
        {
            Vector2 a = points[i], b = points[(i + 1) % points.Count];
            if (a.X != b.X && a.Y != b.Y)
            {
                return false;
            }
        }

        return true;
    }

    private static Box BoxOf(MetafilePath path, Matrix3x2 m)
    {
        RectD b = path.Bounds;
        return BoxOf([new((float)b.Left, (float)b.Top), new((float)b.Right, (float)b.Top), new((float)b.Right, (float)b.Bottom), new((float)b.Left, (float)b.Bottom)], m);
    }

    private static Box BoxOf(ReadOnlySpan<Vector2> points, Matrix3x2 m)
    {
        double x0 = double.PositiveInfinity, y0 = double.PositiveInfinity, x1 = double.NegativeInfinity, y1 = double.NegativeInfinity;
        foreach (Vector2 point in points)
        {
            Vector2 p = Vector2.Transform(point, m);
            x0 = Math.Min(x0, p.X);
            y0 = Math.Min(y0, p.Y);
            x1 = Math.Max(x1, p.X);
            y1 = Math.Max(y1, p.Y);
        }

        return new Box(x0, y0, x1, y1);
    }

    private readonly record struct Box(double X0, double Y0, double X1, double Y1)
    {
        public double Height => Y1 > Y0 ? Y1 - Y0 : 0;

        public double Area => X1 > X0 && Y1 > Y0 ? (X1 - X0) * (Y1 - Y0) : 0;

        public Box Intersect(Box o) => new(Math.Max(X0, o.X0), Math.Max(Y0, o.Y0), Math.Min(X1, o.X1), Math.Min(Y1, o.Y1));

        public Box Union(Box o) => new(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));

        public Box Grow(double by) => new(X0 - by, Y0 - by, X1 + by, Y1 + by);
    }

    // The clip as far as the estimate needs it: where it can show, and the edge work its outline adds to what is drawn through it.
    private readonly record struct Clip(Box Box, double Work, bool IsRectangle, double Segments, double Cover);
}
