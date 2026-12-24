using OneImage.Drawing;
using Path = OneImage.Drawing.Path;

namespace OneImage.Svg.Render;

/// <summary>
/// What drawing a scene once at its natural size asks the renderer to paint, worked out from the render tree alone, so that it does not
/// depend on which tiles are drawn, in which order or how often. <see cref="Area"/> grows with the square of the render scale,
/// <see cref="Rows"/> (the edge work of the paths) with the scale, and <see cref="Shapes"/> (a fixed charge for each thing drawn)
/// not at all.
/// </summary>
internal sealed record PaintCost(double Area, double Rows, double Shapes)
{
    private const double PerShape = 256;

    /// <summary>Gets the pixels painted by a render <paramref name="scaleX"/> by <paramref name="scaleY"/> times the natural size.</summary>
    public double At(double scaleX, double scaleY) => (Area * scaleX * scaleY) + (Rows * scaleY) + Shapes;

    public static PaintCost Of(SvgScene scene)
    {
        var walk = new Walk();
        double area = walk.Nodes(scene.Nodes, new Rect(0, 0, scene.Width, scene.Height), 0);
        return new PaintCost(area, walk.Rows, walk.Shapes * PerShape);
    }

    private readonly record struct Rect(double X0, double Y0, double X1, double Y1)
    {
        public double Area => X1 > X0 && Y1 > Y0 ? (X1 - X0) * (Y1 - Y0) : 0;

        public Rect Intersect(Rect o) => new(Math.Max(X0, o.X0), Math.Max(Y0, o.Y0), Math.Min(X1, o.X1), Math.Min(Y1, o.Y1));
    }

    private sealed class Walk
    {
        // Content shared by many references (pattern tiles, nested documents) is walked once.
        private readonly Dictionary<object, double> _known = [];

        private readonly Dictionary<Path, double> _lengths = [];

        public double Shapes { get; private set; }

        public double Rows { get; private set; }

        public double Nodes(IReadOnlyList<RNode> nodes, Rect view, int depth)
        {
            double sum = 0;
            foreach (RNode n in nodes)
            {
                sum += Node(n, view, depth);
            }

            return sum;
        }

        // The area of content that has units of its own: its path rows mean nothing outside them.
        private double Inside(IReadOnlyList<RNode> nodes, Rect view, int depth)
        {
            double rows = Rows;
            double area = Nodes(nodes, view, depth + 1);
            Rows = rows;
            return area;
        }

        // The area painted for one node, in the units of the view it is seen through.
        private double Node(RNode node, Rect view, int depth)
        {
            Shapes++;
            Rect seen = new Rect(node.X0, node.Y0, node.X1, node.Y1).Intersect(view);
            double area = seen.Area;
            if (!(area > 0) || depth > 64)
            {
                return 0;
            }

            switch (node)
            {
                case RPath p:
                    double painted = 0;
                    System.Numerics.Matrix3x2 transform = p.Ctm.ToMatrix3x2();
                    int height = (int)Math.Min(view.Y1, int.MaxValue / 2);
                    if (p.HasFill)
                    {
                        Rows += PathWork.Estimate(p.Geometry, transform, height);
                        // What the shape covers, not its box: a map or a plot is full of long thin shapes.
                        double inside = Math.Min(area, PathWork.Covered(p.Geometry, transform, view.X1, view.Y1));
                        painted += inside + Pattern(p.FillPaint, inside, depth);
                    }

                    if (p.HasStroke)
                    {
                        // A long thin line paints far less than its box.
                        Path line = p.StrokeGeometry ?? p.Geometry;
                        Rows += PathWork.Estimate(line, transform, height, p.StrokeWidth, p.Dash);
                        double unit = Math.Sqrt(Math.Abs(p.Ctm.Determinant));
                        double covered = Math.Min(area, Length(line) * unit * ((p.StrokeWidth * unit) + 1));
                        painted += covered + Pattern(p.StrokePaint, covered, depth);
                    }

                    return painted;
                case RImage { Nested: { } nested } image:
                    // A nested document is drawn onto its own layer, then composited.
                    double natural = nested.Width * nested.Height;
                    if (!_known.TryGetValue(nested, out double inner))
                    {
                        _known[nested] = inner = Inside(nested.Nodes, new Rect(0, 0, nested.Width, nested.Height), depth);
                    }

                    double scale = natural > 0 ? Math.Abs(image.Ctm.Determinant) * image.Width * image.Height / natural : 0;
                    return area + Math.Min(inner * scale, inner * (area / Math.Max(natural, double.Epsilon)));
                case RLayer layer:
                    // The layer is composited once, once more for each filter primitive; its mask is drawn like a layer.
                    double passes = 1;
                    if (layer.Filters is { } filters)
                    {
                        foreach (RFilter filter in filters)
                        {
                            passes += filter.Primitives.Length;
                            foreach (FePrimitive primitive in filter.Primitives)
                            {
                                passes += primitive is FeMerge merge ? merge.Layers.Length : 0;
                            }
                        }
                    }

                    double total = (area * passes) + Nodes(layer.Children, seen, depth + 1);
                    return layer.Mask is { } mask ? total + Node(mask, seen, depth + 1) : total;
                default:
                    return area;
            }
        }

        // The length of a path along its control points, in its own units.
        private double Length(Path path)
        {
            if (_lengths.TryGetValue(path, out double known))
            {
                return known;
            }

            double length = 0;
            float[] c = path.Coords;
            float x = 0, y = 0, startX = 0, startY = 0;
            int at = 0;
            foreach (byte verb in path.Verbs)
            {
                if ((Verb)verb == Verb.Close)
                {
                    Leg(startX, startY);
                    continue;
                }

                for (int i = Path.CoordCount(verb); i > 0; i -= 2, at += 2)
                {
                    if ((Verb)verb == Verb.Move)
                    {
                        (x, y) = (startX, startY) = (c[at], c[at + 1]);
                    }
                    else
                    {
                        Leg(c[at], c[at + 1]);
                    }
                }
            }

            return _lengths[path] = length;

            void Leg(float toX, float toY)
            {
                double dx = toX - x, dy = toY - y;
                length += Math.Sqrt((dx * dx) + (dy * dy));
                (x, y) = (toX, toY);
            }
        }

        // The tile a pattern paint draws, with what is painted into it.
        private double Pattern(RPaint? paint, double shape, int depth)
        {
            if (paint is not RPatternPaint p || depth > 64)
            {
                return 0;
            }

            double width = p.Width, height = p.Height;
            if (p.TileInBox && p.BBox is { Known: true } box)
            {
                width *= box.Width;
                height *= box.Height;
            }

            double tile = width * height * Math.Abs(p.BaseCtm.Determinant * p.PatternTransform.Determinant);
            if (!(tile > 0))
            {
                return 0;
            }

            if (!_known.TryGetValue(p.Content, out double passes))
            {
                // Content bounds are in the content's own units: what counts is how many times over it covers itself.
                _known[p.Content] = 0;
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                foreach (RNode n in p.Content)
                {
                    (x0, y0, x1, y1) = (Math.Min(x0, n.X0), Math.Min(y0, n.Y0), Math.Max(x1, n.X1), Math.Max(y1, n.Y1));
                }

                var bounds = new Rect(x0, y0, x1, y1);
                passes = bounds.Area > 0 ? Inside(p.Content, bounds, depth) / bounds.Area : 0;
                _known[p.Content] = passes;
            }

            // A tile is drawn once and reused, so a small shape never costs more than the tile it needs.
            return Math.Min(tile, Math.Max(shape, 1)) * (1 + passes);
        }
    }
}
