using System.Numerics;

namespace OneImage.Drawing;

/// <summary>
/// Turns a path into the outline of its stroke: closed contours that, filled non-zero, cover exactly the stroked line.
/// <para>
/// Each figure is flattened (curves within the tolerance), cut into dashes if asked, and every dash or figure becomes one
/// contour: the left edge walked forward, the end cap, the right edge walked back, the start cap. A closed figure becomes two
/// contours, its outer and inner edge. Every contour has the stroke on the same side of its direction, so overlapping
/// contours add up under the non-zero rule and never cancel. Outer corners follow the join style; inner corners use the
/// intersection of the two offset edges when both segments are long enough to reach it, and otherwise pass through the
/// vertex, which keeps the winding right (the body of the stroke is covered by both segments' rectangles anyway). Round joins and
/// caps are cubic arcs of at most 90°; a corner too slight to show a difference from a bevel is emitted as one.
/// </para>
/// <para>
/// The rasterizer adds the partial coverage of overlapping contours at an edge pixel, so where contours lie on top of each
/// other along an edge (a path that doubles back on itself, a two-point closed figure, a cusp) the edge would come out too
/// dark. Such an outline is merged into a union (<c>Path.Resolve</c>) so that overlaps count once. A very long one is not merged,
/// because the union's cost follows the number of crossings, which for a path that keeps doubling back in small steps is far
/// more than the number of contours; it is flagged (<c>Path.UnionCoverage</c>) and the rasterizer takes the union at pixel
/// level. Everything else keeps the cheap outline.
/// </para>
/// </summary>
internal sealed class StrokeBuilder : IDashSink
{
    private const double Kappa4 = 4.0 / 3.0;
    private const int MaxVerbs = 1 << 23;
    private const int MaxCoords = 1 << 25;
    private const double Eps = 1e-9;

    // Turns sharper than this (cosine of the angle between directions) put the two edges of the stroke on top of each other.
    private const double HairpinDot = -0.99;

    // Overlapping outlines with more verbs than this are not merged into a union (see Build).
    internal const int MaxMergeVerbs = 1 << 12;

    // ... nor outlines that cross themselves in more places than this.
    internal const int MaxMergeCrossings = 1 << 16;

    // Figures with more segments than this keep the single outline even where the stroke is wider than a corner (a sweep outline
    // takes up to nine commands per segment, which a plot of millions of points must not).
    private const int MaxSweepSegments = 1 << 16;

    // Turning angle, over a stretch of path 2r long, beyond which the radius of curvature is below the half-width r (a little under 2
    // radians, so the edge case is on the sweep side); and the cosine of the largest turn counted as part of a curve (one radian).
    private const double SweepTurn = 1.9;
    private const double SmoothCos = 0.5403;

    private readonly double _r;
    private readonly StrokeJoin _join;
    private readonly StrokeCap _cap;
    private readonly double _miterLimitSq;
    private readonly double _flatSagitta;

    private byte[] _verbs = new byte[64];
    private float[] _coords = new float[256];
    private int _vn, _cn;
    private bool _pendingMove;

    // With a sink, each contour is handed over as soon as it is closed and its buffers are used again; the totals keep the limits
    // and the merge decision counting the whole outline.
    private IStrokeSink? _sink;
    private int _verbsGone, _coordsGone, _ticks;
    private CancellationToken _cancel;

    private int TotalVerbs => _verbsGone + _vn;
    private bool _overlaps;
    private bool _overlapsWhole;
    private bool _sweep;

    private double[] _pts = new double[64];
    private double[] _ux = new double[32], _uy = new double[32], _len = new double[32];
    private double[] _rev = new double[64];
    private double[] _run = new double[64];
    private double[] _swPos = new double[64], _swTurn = new double[64];

    // Counting mode: the same walk, but only the outline's size and its overlap flag are kept (no verbs or coordinates).
    private bool _countOnly;

    // Culling mode: only the parts of the stroke within reach of this box (path units) are built; see CullFigure.
    private bool _culling;
    private double _cullX0, _cullY0, _cullX1, _cullY1;

    private StrokeBuilder(double width, StrokeJoin join, StrokeCap cap, double miterLimit, double tolerance)
    {
        _r = width / 2;
        _join = join;
        _cap = cap;
        _miterLimitSq = miterLimit * miterLimit;
        _flatSagitta = tolerance * 0.1;
    }

    /// <summary>
    /// Builds the outline. <paramref name="width"/> 0 gives an empty path. Overlapping outlines of more than <paramref name="mergeVerbs"/> verbs are left unmerged and flagged.
    /// <para>
    /// <paramref name="cull"/> is a box in path units that is the only place the outline will be looked at (the image, seen through the
    /// inverse of the drawing transform). A long outline is then built only where it comes within reach of the box: the stretches of the
    /// path that do not are left out, and what remains is the same geometry inside the box. The decision between merging and flagging
    /// is still taken on the size of the whole outline, so the pixels inside the box do not depend on whether it was given.
    /// </para>
    /// </summary>
    public static Path Build(Path path, double width, StrokeJoin join, StrokeCap cap, double miterLimit, ReadOnlySpan<float> dash, double dashOffset, double tolerance, int mergeVerbs = MaxMergeVerbs, (double X0, double Y0, double X1, double Y1)? cull = null, int mergeCrossings = MaxMergeCrossings)
    {
        if (!(width > 0) || path.IsEmpty)
        {
            return Path.Empty;
        }

        var b = new StrokeBuilder(width, join, cap, miterLimit, tolerance);
        FlatPath flat = Flattener.Flatten(path, Matrix3x2.Identity, tolerance, null);

        // A short path is built whole. For a long one, a first pass without storage gives the size and overlap flag of the whole
        // outline; only an outline that will not be merged exactly can be cut down to the box.
        bool culled = false;
        if (cull is { } box && dash.Length == 0 && flat.PointCount >= MinCullPoints && box.X0 <= box.X1 && box.Y0 <= box.Y1 && double.IsFinite(box.X0 + box.Y0 + box.X1 + box.Y1))
        {
            var counter = new StrokeBuilder(width, join, cap, miterLimit, tolerance) { _countOnly = true };
            counter.Figures(flat, null);
            if (counter._vn > mergeVerbs)
            {
                culled = true;
                b._overlapsWhole = counter._overlaps;
                b._culling = true;
                double reach = (b._r * Math.Max(miterLimit, 16)) + (8 * tolerance);
                b._cullX0 = box.X0 - reach;
                b._cullY0 = box.Y0 - reach;
                b._cullX1 = box.X1 + reach;
                b._cullY1 = box.Y1 + reach;
            }
        }

        DashSplitter? dasher = dash.Length > 0 ? new DashSplitter(dash, dashOffset) : null;
        b.Figures(flat, dasher);

        var outline = new Path(b._verbs.AsSpan(0, b._vn).ToArray(), b._coords.AsSpan(0, b._cn).ToArray());
        bool overlaps = culled ? b._overlapsWhole : b._overlaps;
        if (!overlaps)
        {
            return outline;
        }

        // A union of up to a few thousand contours is cheap and exact. Beyond that its cost grows with the number of crossings, which
        // for a long path that keeps doubling back is many times the number of contours (a plotted line drawn as a fine staircase
        // has hundreds of thousands), so the outline is left as it is, flagged to take its coverage from the union at pixel level.
        // A sweep outline is never merged: its rectangles run through each other and share edges and vertices all along, which a
        // geometric union cannot settle, while the per-pixel union takes it as it is.
        return culled || b._sweep || b._vn > mergeVerbs || CrossesMoreThan(outline, tolerance, mergeCrossings) ? new Path(outline.Verbs, outline.Coords, unionCoverage: true) : outline.Resolve(IntersectionRule.NonZero, (float)tolerance);
    }

    private const int MinCullPoints = 512;

    /// <summary>
    /// Walks the outline <see cref="Build"/> would make of the flattened path, one contour at a time: each goes to
    /// <paramref name="sink"/> when it is closed and nothing of it is kept, so memory follows the longest contour instead of the
    /// number of dashes and segments. The sink may also refuse a dash before it is built.
    /// </summary>
    /// <returns>Whether contours lie on top of each other, so the outline needs union coverage, and the number of verbs.</returns>
    public static (bool Overlaps, int Verbs) Walk(FlatPath flat, double width, StrokeJoin join, StrokeCap cap, double miterLimit, ReadOnlySpan<float> dash, double dashOffset, double tolerance, IStrokeSink sink, CancellationToken cancel)
    {
        var b = new StrokeBuilder(width, join, cap, miterLimit, tolerance) { _sink = sink, _cancel = cancel };
        b.Figures(flat, dash.Length > 0 ? new DashSplitter(dash, dashOffset) : null);
        return (b._overlaps, b.TotalVerbs);
    }

    // The union's memory and time follow the number of places where edges cross or run along each other, which the length of a path does not show: a
    // thousand long segments that cross each other make hundreds of thousands. Counted over the outline, stopping at the limit.
    private static bool CrossesMoreThan(Path outline, double tolerance, int limit)
    {
        FlatPath flat = Flattener.Flatten(outline, Matrix3x2.Identity, tolerance, null);
        var edges = new (float MinX, float MaxX, float X0, float Y0, float X1, float Y1)[flat.PointCount];
        int count = 0, begin = 0;
        for (int f = 0; f < flat.FigureCount; f++)
        {
            int end = flat.Ends[f];
            for (int i = begin, previous = end - 1; i < end; previous = i++)
            {
                float x0 = flat.Xy[2 * previous], y0 = flat.Xy[(2 * previous) + 1], x1 = flat.Xy[2 * i], y1 = flat.Xy[(2 * i) + 1];
                edges[count++] = (Math.Min(x0, x1), Math.Max(x0, x1), x0, y0, x1, y1);
            }

            begin = end;
        }

        Array.Sort(edges, 0, count);
        int crossings = 0;
        for (int i = 0; i < count; i++)
        {
            var a = edges[i];
            for (int j = i + 1; j < count && edges[j].MinX <= a.MaxX; j++)
            {
                var b = edges[j];
                if (Meet(a.X0, a.Y0, a.X1, a.Y1, b.X0, b.Y0, b.X1, b.Y1) && ++crossings > limit)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Whether two edges cross, or lie along one line with a stretch in common: either way the union has to split them.
    private static bool Meet(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double ux = bx - ax, uy = by - ay, vx = dx - cx, vy = dy - cy;
        double p = (ux * (cy - ay)) - (uy * (cx - ax)), q = (ux * (dy - ay)) - (uy * (dx - ax));
        if (p == 0 && q == 0)
        {
            return Math.Abs(ux) >= Math.Abs(uy)
                ? Math.Max(Math.Min(ax, bx), Math.Min(cx, dx)) < Math.Min(Math.Max(ax, bx), Math.Max(cx, dx))
                : Math.Max(Math.Min(ay, by), Math.Min(cy, dy)) < Math.Min(Math.Max(ay, by), Math.Max(cy, dy));
        }

        if (!((p > 0 && q < 0) || (p < 0 && q > 0)))
        {
            return false;
        }

        double r = (vx * (ay - cy)) - (vy * (ax - cx)), t = (vx * (by - cy)) - (vy * (bx - cx));
        return (r > 0 && t < 0) || (r < 0 && t > 0);
    }

    private void Figures(FlatPath flat, DashSplitter? dasher)
    {
        int begin = 0;
        for (int f = 0; f < flat.FigureCount; f++)
        {
            int end = flat.Ends[f];
            int n = end - begin;
            if (n > 0)
            {
                Figure(flat.Xy.AsSpan(2 * begin, 2 * n), n, flat.Closed[f], dasher);
            }

            begin = end;
        }
    }

    void IDashSink.Dash(double[] xy, int count, bool closed, double dirX, double dirY)
    {
        Tick();
        if (_sink != null && !closed && _sink.Skips(xy, count, _r * Math.Max(Math.Sqrt(_miterLimitSq), 1.5), TotalVerbs, _overlaps))
        {
            // Counted as the plain straight dash it usually is, so the limit does not depend on what is in view.
            Add(4, 0);
            _vn--;
            _verbsGone += 5;
            return;
        }

        if (closed)
        {
            Contour(xy, count, true, true, 1, 0);
            return;
        }

        // A zero-length dash is a dot: it needs a direction for a square cap, and shows nothing with a butt cap.
        Contour(xy, count, false, true, dirX, dirY);
    }

    private void Figure(ReadOnlySpan<float> xyf, int n, bool closed, DashSplitter? dasher)
    {
        double[] p = Grow(ref _pts, 2 * n);
        for (int i = 0; i < 2 * n; i++)
        {
            p[i] = xyf[i];
        }

        n = Dedupe(p, n, closed);
        if (n == 1)
        {
            // M p L p Z is a dot; a lone M p draws nothing (the flattener cannot tell M p L p from M p, so open ones draw nothing).
            if (closed && dasher == null)
            {
                Dot(p[0], p[1], 1, 0);
            }

            return;
        }

        if (dasher == null)
        {
            if (_culling)
            {
                CullFigure(p, n, closed);
                return;
            }

            Contour(p, n, closed, false, 1, 0);
        }
        else
        {
            dasher.Split(p, n, closed, this);
        }
    }

    // Strokes only the stretches of a figure that come within reach of the culling box: a segment is near when its bounding box meets
    // the box grown by the longest reach of a join or cap. Each run of near segments becomes an open stroke of its own. The ends of a
    // run lie outside the grown box, so the caps and the joins that were dropped are all further from the box than they reach, and
    // what lies inside it (the same joins, the same edges) is exactly that of the whole figure. A closed figure with some far
    // segment is opened after that segment.
    private void CullFigure(double[] p, int n, bool closed)
    {
        int segs = closed ? n : n - 1;
        int start = 0;
        if (closed)
        {
            int far = -1;
            for (int i = 0; i < segs; i++)
            {
                if (!Near(p, n, i))
                {
                    far = i;
                    break;
                }
            }

            if (far < 0)
            {
                Contour(p, n, true, false, 1, 0);
                return;
            }

            start = far + 1;
        }

        int count = 0;
        for (int k = 0; k < segs; k++)
        {
            int i = (start + k) % n;
            if (Near(p, n, i))
            {
                int j = (i + 1) % n;
                if (count == 0)
                {
                    _run[0] = p[2 * i];
                    _run[1] = p[(2 * i) + 1];
                    count = 1;
                }

                if (2 * (count + 1) > _run.Length)
                {
                    Array.Resize(ref _run, _run.Length * 2);
                }

                _run[2 * count] = p[2 * j];
                _run[(2 * count) + 1] = p[(2 * j) + 1];
                count++;
            }
            else if (count > 0)
            {
                Contour(_run, count, false, false, 1, 0);
                count = 0;
            }
        }

        if (count > 0)
        {
            Contour(_run, count, false, false, 1, 0);
        }
    }

    private bool Near(double[] p, int n, int i)
    {
        int j = (i + 1) % n;
        double x0 = p[2 * i], y0 = p[(2 * i) + 1], x1 = p[2 * j], y1 = p[(2 * j) + 1];
        return Math.Max(x0, x1) >= _cullX0 && Math.Min(x0, x1) <= _cullX1 && Math.Max(y0, y1) >= _cullY0 && Math.Min(y0, y1) <= _cullY1;
    }

    // Removes repeated points (and, for a closed figure, a last point equal to the first). Returns the new count.
    private static int Dedupe(double[] p, int n, bool closed)
    {
        int m = 1;
        for (int i = 1; i < n; i++)
        {
            double dx = p[2 * i] - p[2 * (m - 1)], dy = p[(2 * i) + 1] - p[(2 * (m - 1)) + 1];
            if ((dx * dx) + (dy * dy) > 1e-18)
            {
                p[2 * m] = p[2 * i];
                p[(2 * m) + 1] = p[(2 * i) + 1];
                m++;
            }
        }

        if (closed && m > 1)
        {
            double dx = p[2 * (m - 1)] - p[0], dy = p[(2 * (m - 1)) + 1] - p[1];
            if ((dx * dx) + (dy * dy) <= 1e-18)
            {
                m--;
            }
        }

        return m;
    }

    /// <summary>Strokes one polyline (already free of repeats unless <paramref name="piece"/>, which dashes may produce).</summary>
    private void Contour(double[] p, int n, bool closed, bool piece, double dirX, double dirY)
    {
        if (piece && !closed)
        {
            n = Dedupe(p, n, false);
            if (n == 1)
            {
                if (_cap != StrokeCap.Butt)
                {
                    Dot(p[0], p[1], dirX, dirY);
                }

                return;
            }
        }

        if (closed && n < 2)
        {
            return;
        }

        int m = closed ? n : n - 1;
        EnsureDirs(m + 2);
        Directions(p, n, m);
        if (NeedsSweep(n, m, closed))
        {
            Sweep(p, n, m, closed);
            return;
        }

        _pendingMove = true;
        Side(p, n, closed, hairpinOuter: true);
        if (closed)
        {
            Close();
            // The inner (or outer) edge: the same figure walked backwards.
            double[] q = Reverse(p, n);
            Directions(q, n, m);
            _pendingMove = true;
            Side(q, n, true, hairpinOuter: false);
            Close();
            return;
        }

        double ex = p[2 * (n - 1)], ey = p[(2 * (n - 1)) + 1];
        Cap(ex, ey, _ux[m - 1], _uy[m - 1]);
        double[] r = Reverse(p, n);
        Directions(r, n, m);
        Side(r, n, false, hairpinOuter: false);
        Cap(r[2 * (n - 1)], r[(2 * (n - 1)) + 1], _ux[m - 1], _uy[m - 1]);
        Close();
    }

    // Whether the stroke is wider than a curve is round: the half-width exceeds the radius of curvature over a run of corners. The
    // inner offset edge then runs backwards over a stretch of the path, and a single outline with the stroke on one side stops being
    // a union of what the segments sweep (holes where the reversed loops cancel the body). A curve flattened into short segments
    // has a large 2t against a segment length at every vertex without being a problem, so the test is on the turning angle
    // accumulated over a stretch of path 2r long: it exceeds 2 radians exactly where the radius of curvature is below r. Turns are
    // signed, so a zigzag cancels; turns of more than one radian are corners, not parts of a curve, and keep the single outline
    // (they are cut at the intersection of the offset edges or pass through the vertex, as for any polyline).
    private bool NeedsSweep(int n, int m, bool closed)
    {
        if (m > MaxSweepSegments)
        {
            return false;
        }

        int count = closed ? 2 * n : n;
        double[] pos = Grow(ref _swPos, count), turn = Grow(ref _swTurn, count);
        double perimeter = 0;
        for (int i = 0; i < m; i++)
        {
            perimeter += _len[i];
        }

        double at = 0;
        for (int u = 0; u < count; u++)
        {
            int v = u % n;
            if (u > 0 && v == 0)
            {
                at = perimeter;
            }

            pos[u] = at;
            double t = 0;
            if (closed || (v > 0 && v < n - 1))
            {
                int a = (v + m - 1) % m, b = v % m;
                double cross = (_ux[a] * _uy[b]) - (_uy[a] * _ux[b]);
                double dot = (_ux[a] * _ux[b]) + (_uy[a] * _uy[b]);
                if (dot > SmoothCos)
                {
                    t = cross * (1 + (cross * cross / 6));
                }
            }

            turn[u] = t;
            if (v < m)
            {
                at += _len[v];
            }
        }

        double reach = Math.Min(2 * _r, perimeter);
        int hi = -1;
        double sum = 0;
        int starts = closed ? n : count;
        for (int lo = 0; lo < starts; lo++)
        {
            while (hi + 1 < count && pos[hi + 1] <= pos[lo] + reach && (!closed || hi + 1 < lo + n))
            {
                hi++;
                sum += turn[hi];
            }

            if (Math.Abs(sum) > SweepTurn)
            {
                return true;
            }

            if (hi >= lo)
            {
                sum -= turn[lo];
            }
            else
            {
                hi = lo;
                sum = 0;
            }
        }

        return false;
    }

    // The stroke as the union of what its parts sweep, each part its own closed contour with the same orientation (the
    // non-zero rule, or the union the outline is flagged for, then counts every overlap once): a rectangle per segment, the outer
    // wedge of every corner (with the join style) and the cap shapes. Nothing depends on how the inner offset edges cross.
    private void Sweep(double[] p, int n, int m, bool closed)
    {
        _overlaps = true;
        _sweep = true;
        for (int i = 0; i < m; i++)
        {
            int j = (i + 1) % n;
            double nx = -_uy[i] * _r, ny = _ux[i] * _r;
            _pendingMove = true;
            To(p[2 * i] + nx, p[(2 * i) + 1] + ny);
            To(p[2 * j] + nx, p[(2 * j) + 1] + ny);
            To(p[2 * j] - nx, p[(2 * j) + 1] - ny);
            To(p[2 * i] - nx, p[(2 * i) + 1] - ny);
            Close();
        }

        int first = closed ? 0 : 1, last = closed ? n : n - 1;
        for (int i = first; i < last; i++)
        {
            Wedge(p[2 * i], p[(2 * i) + 1], (i + m - 1) % m, i % m, m);
        }

        if (!closed && _cap != StrokeCap.Butt)
        {
            CapShape(p[2 * (n - 1)], p[(2 * (n - 1)) + 1], _ux[m - 1], _uy[m - 1]);
            CapShape(p[0], p[1], -_ux[0], -_uy[0]);
        }
    }

    // The outer side of the corner at (vx, vy) as a closed polygon. Directions at index m and m + 1 are scratch.
    private void Wedge(double vx, double vy, int a, int b, int scratch)
    {
        double cross = (_ux[a] * _uy[b]) - (_uy[a] * _ux[b]);
        double dot = (_ux[a] * _ux[b]) + (_uy[a] * _uy[b]);
        if (Math.Abs(cross) < Eps && dot > 0)
        {
            return;
        }

        if (cross > 0)
        {
            // The outer side is on the right: walk the corner backwards, where it is on the left.
            _ux[scratch] = -_ux[b];
            _uy[scratch] = -_uy[b];
            _ux[scratch + 1] = -_ux[a];
            _uy[scratch + 1] = -_uy[a];
            a = scratch;
            b = scratch + 1;
        }

        // The polygon is the vertex, both offset points and whatever the join adds between them.
        double n1x = -_uy[a] * _r, n1y = _ux[a] * _r, n2x = -_uy[b] * _r, n2y = _ux[b] * _r;
        _pendingMove = true;
        To(vx, vy);
        To(vx + n1x, vy + n1y);
        Join(vx, vy, a, b, hairpinOuter: true);
        To(vx + n2x, vy + n2y);
        Close();
    }

    private void CapShape(double ex, double ey, double dx, double dy)
    {
        double lx = -dy * _r, ly = dx * _r;
        _pendingMove = true;
        To(ex + lx, ey + ly);
        Cap(ex, ey, dx, dy);
        if (_cap == StrokeCap.Square)
        {
            To(ex - lx, ey - ly);
        }

        Close();
    }

    private double[] Reverse(double[] p, int n)
    {
        double[] q = Grow(ref _rev, 2 * n);
        for (int i = 0; i < n; i++)
        {
            q[2 * i] = p[2 * (n - 1 - i)];
            q[(2 * i) + 1] = p[(2 * (n - 1 - i)) + 1];
        }

        return q;
    }

    private void EnsureDirs(int m)
    {
        if (m > _ux.Length)
        {
            int size = Math.Max(m, _ux.Length * 2);
            Array.Resize(ref _ux, size);
            Array.Resize(ref _uy, size);
            Array.Resize(ref _len, size);
        }
    }

    private void Directions(double[] p, int n, int m)
    {
        for (int i = 0; i < m; i++)
        {
            int j = (i + 1) % n;
            double dx = p[2 * j] - p[2 * i], dy = p[(2 * j) + 1] - p[(2 * i) + 1];
            double l = Math.Sqrt((dx * dx) + (dy * dy));
            _len[i] = l;
            _ux[i] = dx / l;
            _uy[i] = dy / l;
        }
    }

    // Walks the left edge of the polyline in its direction. Directions must be filled in for p.
    private void Side(double[] p, int n, bool closed, bool hairpinOuter)
    {
        int m = closed ? n : n - 1;
        if (!closed)
        {
            To(p[0] - (_uy[0] * _r), p[1] + (_ux[0] * _r));
            for (int i = 1; i < n - 1; i++)
            {
                Join(p[2 * i], p[(2 * i) + 1], i - 1, i, hairpinOuter);
            }

            To(p[2 * (n - 1)] - (_uy[m - 1] * _r), p[(2 * (n - 1)) + 1] + (_ux[m - 1] * _r));
            return;
        }

        for (int i = 0; i < n; i++)
        {
            Join(p[2 * i], p[(2 * i) + 1], (i + m - 1) % m, i, hairpinOuter);
        }
    }

    // The corner at (vx, vy) between segment a (arriving) and segment b (leaving); emits points of the left edge.
    private void Join(double vx, double vy, int a, int b, bool hairpinOuter)
    {
        double u1x = _ux[a], u1y = _uy[a], u2x = _ux[b], u2y = _uy[b];
        double n1x = -u1y * _r, n1y = u1x * _r, n2x = -u2y * _r, n2y = u2x * _r;
        double cross = (u1x * u2y) - (u1y * u2x);
        double dot = (u1x * u2x) + (u1y * u2y);
        if (dot < HairpinDot)
        {
            _overlaps = true;
        }

        bool straight = Math.Abs(cross) < Eps;
        if (straight && dot > 0)
        {
            To(vx + n2x, vy + n2y);
            return;
        }

        bool inner = straight ? !hairpinOuter : cross > 0;
        double k = 1 + dot;
        if (inner)
        {
            // The offset edges meet at distance r·tan(φ/2) back along both segments.
            double t = _r * Math.Abs(cross) / k;
            if (!straight && k > Eps && t <= Math.Min(_len[a], _len[b]))
            {
                To(vx + ((n1x + n2x) / k), vy + ((n1y + n2y) / k));
            }
            else
            {
                To(vx + n1x, vy + n1y);
                To(vx, vy);
                To(vx + n2x, vy + n2y);
            }

            return;
        }

        switch (_join)
        {
            case StrokeJoin.Miter:
                // Miter length over half-width is 1 / cos(φ/2) = sqrt(2 / (1 + cos φ)); SVG cuts to a bevel past the limit.
                if (!straight && k > Eps && 2 / k <= _miterLimitSq)
                {
                    To(vx + ((n1x + n2x) / k), vy + ((n1y + n2y) / k));
                    return;
                }

                break;
            case StrokeJoin.Square:
                {
                    double phi = Math.Atan2(Math.Abs(cross), dot);
                    double e = _r * Math.Tan(phi / 4);
                    To(vx + n1x + (u1x * e), vy + n1y + (u1y * e));
                    To(vx + n2x - (u2x * e), vy + n2y - (u2y * e));
                    return;
                }

            case StrokeJoin.Round:
                {
                    double phi = Math.Atan2(Math.Abs(cross), dot);
                    if (_r * (1 - Math.Cos(phi / 2)) >= _flatSagitta)
                    {
                        To(vx + n1x, vy + n1y);
                        Arc(vx, vy, n1x, n1y, -phi);
                        return;
                    }

                    break;
                }
        }

        To(vx + n1x, vy + n1y);
        To(vx + n2x, vy + n2y);
    }

    // The end of the left edge is at E + r·left(d); finish the stroke end so the right edge can start at E − r·left(d).
    private void Cap(double ex, double ey, double dx, double dy)
    {
        double lx = -dy * _r, ly = dx * _r;
        switch (_cap)
        {
            case StrokeCap.Square:
                To(ex + lx + (dx * _r), ey + ly + (dy * _r));
                To(ex - lx + (dx * _r), ey - ly + (dy * _r));
                break;
            case StrokeCap.Round:
                Arc(ex, ey, lx, ly, -Math.PI);
                break;
        }
    }

    private void Dot(double x, double y, double dx, double dy)
    {
        double r = _r;
        if (_cap == StrokeCap.Round)
        {
            _pendingMove = true;
            To(x + r, y);
            Arc(x, y, r, 0, 2 * Math.PI);
            Close();
        }
        else if (_cap == StrokeCap.Square)
        {
            double lx = -dy * r, ly = dx * r, fx = dx * r, fy = dy * r;
            _pendingMove = true;
            To(x - lx - fx, y - ly - fy);
            To(x + lx - fx, y + ly - fy);
            To(x + lx + fx, y + ly + fy);
            To(x - lx + fx, y - ly + fy);
            Close();
        }
    }

    // Appends cubic pieces of at most 90° from the point center + v, turning by sweep (radians, positive is x toward y).
    private void Arc(double cx, double cy, double vx, double vy, double sweep)
    {
        int pieces = Math.Max(1, (int)Math.Ceiling((Math.Abs(sweep) / (Math.PI / 2)) - 1e-9));
        double da = sweep / pieces;
        double k = Kappa4 * Math.Tan(da / 4);
        double cos = Math.Cos(da), sin = Math.Sin(da);
        for (int i = 0; i < pieces; i++)
        {
            double wx = (vx * cos) - (vy * sin), wy = (vx * sin) + (vy * cos);
            Cubic(cx + vx - (vy * k), cy + vy + (vx * k), cx + wx + (wy * k), cy + wy - (wx * k), cx + wx, cy + wy);
            vx = wx;
            vy = wy;
        }
    }

    private void To(double x, double y)
    {
        if (_pendingMove)
        {
            Add(0, 2);
            _pendingMove = false;
        }
        else
        {
            Add(1, 2);
        }

        if (_countOnly)
        {
            _cn += 2;
            return;
        }

        _coords[_cn++] = (float)x;
        _coords[_cn++] = (float)y;
    }

    private void Cubic(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        Add(3, 6);
        if (_countOnly)
        {
            _cn += 6;
            return;
        }

        _coords[_cn++] = (float)x1;
        _coords[_cn++] = (float)y1;
        _coords[_cn++] = (float)x2;
        _coords[_cn++] = (float)y2;
        _coords[_cn++] = (float)x3;
        _coords[_cn++] = (float)y3;
    }

    private void Close()
    {
        Add(4, 0);
        if (_sink != null)
        {
            _sink.Contour(_verbs.AsSpan(0, _vn), _coords.AsSpan(0, _cn));
            _verbsGone += _vn;
            _coordsGone += _cn;
            _vn = 0;
            _cn = 0;
        }
    }

    private void Tick()
    {
        if ((++_ticks & 0xFFF) == 0)
        {
            _cancel.ThrowIfCancellationRequested();
        }
    }

    private void Add(byte verb, int coords)
    {
        Tick();
        if (TotalVerbs >= MaxVerbs || _coordsGone + _cn + coords > MaxCoords)
        {
            throw new ImageLimitException("The stroke outline has too many segments.");
        }

        if (_countOnly)
        {
            _vn++;
            return;
        }

        if (_vn == _verbs.Length)
        {
            Array.Resize(ref _verbs, _verbs.Length * 2);
        }

        if (_cn + coords > _coords.Length)
        {
            Array.Resize(ref _coords, Math.Max(_coords.Length * 2, _cn + coords));
        }

        _verbs[_vn++] = verb;
    }

    private static double[] Grow(ref double[] a, int min)
    {
        if (a.Length < min)
        {
            a = new double[Math.Max(min, a.Length * 2)];
        }

        return a;
    }
}
