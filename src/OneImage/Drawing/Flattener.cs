using System.Numerics;

namespace OneImage.Drawing;

/// <summary>Straight-segment figures: interleaved x, y floats, the end index (in points) of each figure, and whether each was closed.</summary>
internal sealed class FlatPath
{
    private readonly int _limit;
    private int _figureCount;

    public FlatPath(int limit) => _limit = limit;

    /// <summary>Empties the path, keeping its buffers, so one instance can flatten many paths in turn.</summary>
    public void Reset()
    {
        _figureCount = 0;
        PointCount = 0;
        Cancel = default;
        OriginX = 0;
        OriginY = 0;
        SnapToGrid = false;
    }

    /// <summary>
    /// Points are rounded to a fixed grid of device positions as they are added (see <see cref="Flattener.FlattenRelative"/>).
    /// </summary>
    public bool SnapToGrid { get; set; }

    /// <summary>Stops a long flattening.</summary>
    public CancellationToken Cancel { get; set; }

    /// <summary>
    /// Integer device position of the coordinate origin of <see cref="Xy"/>. Zero for paths flattened in device space; after
    /// <see cref="Flattener.FlattenRelative"/> a point's device position is its stored value plus this.
    /// </summary>
    public double OriginX { get; set; }

    /// <summary>See <see cref="OriginX"/>.</summary>
    public double OriginY { get; set; }

    public float[] Xy { get; private set; } = new float[64];

    public int PointCount { get; private set; }

    public int[] Ends { get; private set; } = new int[4];

    public bool[] Closed { get; private set; } = new bool[4];

    public int FigureCount => _figureCount;

    public int CurrentFigureStart => _figureCount == 0 ? 0 : Ends[_figureCount - 1];

    public void AddPoint(double x, double y)
    {
        if (SnapToGrid)
        {
            x = Math.Floor((x * Flattener.GridSteps) + 0.5) / Flattener.GridSteps;
            y = Math.Floor((y * Flattener.GridSteps) + 0.5) / Flattener.GridSteps;
        }

        int n = PointCount;
        if (n > CurrentFigureStart && Xy[(2 * n) - 2] == (float)x && Xy[(2 * n) - 1] == (float)y)
        {
            return; // a repeated vertex adds nothing
        }

        if (n >= _limit)
        {
            throw new ImageLimitException($"The path flattens to more than {_limit} points.");
        }

        if ((n & 0xFFF) == 0xFFF)
        {
            Cancel.ThrowIfCancellationRequested();
        }

        if (2 * (n + 1) > Xy.Length)
        {
            Xy = Grow(Xy, 2 * (n + 1));
        }

        Xy[2 * n] = (float)x;
        Xy[(2 * n) + 1] = (float)y;
        PointCount = n + 1;
    }

    public void EndFigure(bool closed)
    {
        if (_figureCount == Ends.Length)
        {
            Ends = Grow(Ends, _figureCount + 1);
            Closed = Grow(Closed, _figureCount + 1);
        }

        Ends[_figureCount] = PointCount;
        Closed[_figureCount] = closed;
        _figureCount++;
    }

    private static T[] Grow<T>(T[] a, int min)
    {
        var r = new T[Math.Max(min, a.Length * 2)];
        a.AsSpan().CopyTo(r);
        return r;
    }
}

/// <summary>
/// Turns a path into straight segments. Curves are cut into equal parameter steps, enough that the chord strays from the curve
/// by at most the tolerance (for a cubic the bound is 3/4·d/n², d being the larger second difference of the control points).
/// </summary>
internal static class Flattener
{
    private const int MaxStepsPerCurve = 4096;

    /// <summary>Grid of the points <see cref="FlattenRelative"/> stores, in steps per pixel (a power of two, so the rounding is exact).</summary>
    internal const double GridSteps = 4096;

    /// <summary>
    /// Flattens <paramref name="path"/> after applying <paramref name="matrix"/>. When <paramref name="clip"/> is given (device
    /// coordinates), a curve whose control polygon lies entirely outside it is replaced by its chord: the curve cannot enter the
    /// box, and the chord keeps the same winding, so work stays bounded however far away or large a curve is.
    /// </summary>
    public static FlatPath Flatten(Path path, Matrix3x2 matrix, double tolerance, (double X0, double Y0, double X1, double Y1)? clip) =>
        Flatten(path, matrix, tolerance, clip, new FlatPath(Path.MaxFlattenedPoints));

    /// <summary>Like the overload without a target, appending into an empty <paramref name="flat"/> (see <see cref="FlatPath.Reset"/>).</summary>
    public static FlatPath Flatten(Path path, Matrix3x2 matrix, double tolerance, (double X0, double Y0, double X1, double Y1)? clip, FlatPath flat) =>
        Run(path.Verbs, path.Coords, new Xf(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32, matrix.IsIdentity), tolerance, clip, flat);

    /// <summary>
    /// Flattens for rasterizing, with coordinates stored relative to an integer origin that moves with the path (recorded in
    /// <see cref="FlatPath.OriginX"/>/<see cref="FlatPath.OriginY"/>). The integer part of the matrix translation is not applied
    /// to the points but added to the origin, and the origin is the floor of the smallest control point; so two placements of a
    /// path that differ by a whole-pixel translation produce bit-identical stored points. The device position of a point is its
    /// stored value plus the origin. <paramref name="clip"/> is in device coordinates.
    /// </summary>
    public static FlatPath FlattenRelative(Path path, Matrix3x2 matrix, double tolerance, (double X0, double Y0, double X1, double Y1)? clip, FlatPath flat)
    {
        if (!float.IsFinite(matrix.M31) || !float.IsFinite(matrix.M32))
        {
            throw new ImageOperationException("The transform moves a path coordinate out of the finite range.");
        }

        double ipx = Math.Floor((double)matrix.M31), ipy = Math.Floor((double)matrix.M32);
        double fx = matrix.M31 - ipx, fy = matrix.M32 - ipy;
        double m11 = matrix.M11, m12 = matrix.M12, m21 = matrix.M21, m22 = matrix.M22;
        float[] coords = path.Coords;
        bool identity = matrix.IsIdentity;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i + 1 < coords.Length; i += 2)
        {
            double x = ((double)coords[i] * m11) + ((double)coords[i + 1] * m21) + fx;
            double y = ((double)coords[i] * m12) + ((double)coords[i + 1] * m22) + fy;
            if (!double.IsFinite(x) || !double.IsFinite(y) || (!identity && (Math.Abs(x) > 3e38 || Math.Abs(y) > 3e38)))
            {
                throw new ImageOperationException("The transform moves a path coordinate out of the finite range.");
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        // A path spanning more than a float can hold relative to its own corner keeps its absolute coordinates; at that size a
        // whole-pixel move is below the precision anyway.
        bool huge = maxX - minX > 1e38 || maxY - minY > 1e38;
        double ox = minX == double.MaxValue || huge ? 0 : Math.Floor(minX), oy = minY == double.MaxValue || huge ? 0 : Math.Floor(minY);
        return FlattenAt(path.Verbs, coords, matrix, ox, oy, tolerance, clip, flat);
    }

    /// <summary>
    /// The second half of <see cref="FlattenRelative"/>, for a caller that knows the path's corner: (<paramref name="ox"/>,
    /// <paramref name="oy"/>) is the floor of the smallest transformed control point, the whole-pixel part of the translation left out.
    /// The verbs may be one part of a larger path, which then flattens to the same points as that part of the whole.
    /// </summary>
    public static FlatPath FlattenAt(ReadOnlySpan<byte> verbs, ReadOnlySpan<float> coords, Matrix3x2 matrix, double ox, double oy, double tolerance, (double X0, double Y0, double X1, double Y1)? clip, FlatPath flat)
    {
        double ipx = Math.Floor((double)matrix.M31), ipy = Math.Floor((double)matrix.M32);
        double fx = matrix.M31 - ipx, fy = matrix.M32 - ipy;
        double m11 = matrix.M11, m12 = matrix.M12, m21 = matrix.M21, m22 = matrix.M22;
        bool identity = matrix.IsIdentity;
        flat.OriginX = ipx + ox;
        flat.OriginY = ipy + oy;

        // Stored points are floats relative to the path's own corner, so their rounding would depend on how far each lies from
        // that corner, and the corner depends on the other contours of the path (a glyph came out a level different inside a
        // whole line than on its own). Rounding the points to a fixed grid of device positions first makes each stored value a
        // function of its own position alone: the grid step is a power of two, so a snapped value is exact in a float as long as
        // it is within 4096 px of the corner, and the origin is a whole number, so subtracting it is exact too. The step is
        // 1/4096 px, about 0.03 of a level of coverage.
        flat.SnapToGrid = true;
        (double, double, double, double)? local = clip is { } k ? (k.X0 - flat.OriginX, k.Y0 - flat.OriginY, k.X1 - flat.OriginX, k.Y1 - flat.OriginY) : null;
        return Run(verbs, coords, new Xf(m11, m12, m21, m22, fx - ox, fy - oy, identity && ox == 0 && oy == 0 && fx == 0 && fy == 0), tolerance, local, flat);
    }

    private readonly record struct Xf(double M11, double M12, double M21, double M22, double Tx, double Ty, bool Identity);

    private static FlatPath Run(ReadOnlySpan<byte> verbs, ReadOnlySpan<float> coords, Xf matrix, double tolerance, (double X0, double Y0, double X1, double Y1)? clip, FlatPath flat)
    {
        bool identity = matrix.Identity;
        int c = 0;
        double cx = 0, cy = 0, sx = 0, sy = 0;
        bool inFigure = false;
        for (int v = 0; v < verbs.Length; v++)
        {
            switch ((Verb)verbs[v])
            {
                case Verb.Move:
                    if (inFigure)
                    {
                        flat.EndFigure(false);
                    }

                    Read(coords, ref c, matrix, identity, out cx, out cy);
                    sx = cx;
                    sy = cy;
                    flat.AddPoint(cx, cy);
                    inFigure = true;
                    break;
                case Verb.Line:
                    Read(coords, ref c, matrix, identity, out double lx, out double ly);
                    flat.AddPoint(lx, ly);
                    cx = lx;
                    cy = ly;
                    break;
                case Verb.Quad:
                    Read(coords, ref c, matrix, identity, out double qx, out double qy);
                    Read(coords, ref c, matrix, identity, out double ex, out double ey);
                    Quad(flat, cx, cy, qx, qy, ex, ey, tolerance, clip);
                    cx = ex;
                    cy = ey;
                    break;
                case Verb.Cubic:
                    Read(coords, ref c, matrix, identity, out double ax, out double ay);
                    Read(coords, ref c, matrix, identity, out double bx, out double by);
                    Read(coords, ref c, matrix, identity, out double dx, out double dy);
                    Cubic(flat, cx, cy, ax, ay, bx, by, dx, dy, tolerance, clip);
                    cx = dx;
                    cy = dy;
                    break;
                default:
                    flat.EndFigure(true);
                    inFigure = false;
                    cx = sx;
                    cy = sy;
                    break;
            }
        }

        if (inFigure)
        {
            flat.EndFigure(false);
        }

        return flat;
    }

    private static void Read(ReadOnlySpan<float> coords, ref int c, in Xf m, bool identity, out double x, out double y)
    {
        float fx = coords[c], fy = coords[c + 1];
        c += 2;
        if (identity)
        {
            x = fx;
            y = fy;
            return;
        }

        // Double arithmetic: a large scale cannot overflow float here, and non-finite results are rejected below.
        x = ((double)fx * m.M11) + ((double)fy * m.M21) + m.Tx;
        y = ((double)fx * m.M12) + ((double)fy * m.M22) + m.Ty;
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 3e38 || Math.Abs(y) > 3e38)
        {
            throw new ImageOperationException("The transform moves a path coordinate out of the finite range.");
        }
    }

    private static bool Outside(double minX, double minY, double maxX, double maxY, (double X0, double Y0, double X1, double Y1)? clip) =>
        clip is { } k && (maxX < k.X0 - 1 || minX > k.X1 + 1 || maxY < k.Y0 - 1 || minY > k.Y1 + 1);

    private static void Quad(FlatPath flat, double x0, double y0, double x1, double y1, double x2, double y2, double tol, (double X0, double Y0, double X1, double Y1)? clip)
    {
        if (Outside(Math.Min(x0, Math.Min(x1, x2)), Math.Min(y0, Math.Min(y1, y2)), Math.Max(x0, Math.Max(x1, x2)), Math.Max(y0, Math.Max(y1, y2)), clip))
        {
            flat.AddPoint(x2, y2);
            return;
        }

        double ddx = x0 - (2 * x1) + x2, ddy = y0 - (2 * y1) + y2;
        double dd = Math.Sqrt((ddx * ddx) + (ddy * ddy));
        int n = Steps(Math.Sqrt(dd / (4 * tol)));
        for (int i = 1; i < n; i++)
        {
            double t = (double)i / n, u = 1 - t;
            flat.AddPoint((u * u * x0) + (2 * u * t * x1) + (t * t * x2), (u * u * y0) + (2 * u * t * y1) + (t * t * y2));
        }

        flat.AddPoint(x2, y2);
    }

    private static void Cubic(FlatPath flat, double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, double tol, (double X0, double Y0, double X1, double Y1)? clip)
    {
        double minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3)), maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        double minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3)), maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        if (Outside(minX, minY, maxX, maxY, clip))
        {
            flat.AddPoint(x3, y3);
            return;
        }

        double ax = x0 - (2 * x1) + x2, ay = y0 - (2 * y1) + y2;
        double bx = x1 - (2 * x2) + x3, by = y1 - (2 * y2) + y3;
        double dd = Math.Max(Math.Sqrt((ax * ax) + (ay * ay)), Math.Sqrt((bx * bx) + (by * by)));
        int n = Steps(Math.Sqrt(0.75 * dd / tol));
        for (int i = 1; i < n; i++)
        {
            double t = (double)i / n, u = 1 - t;
            double w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            flat.AddPoint((w0 * x0) + (w1 * x1) + (w2 * x2) + (w3 * x3), (w0 * y0) + (w1 * y1) + (w2 * y2) + (w3 * y3));
        }

        flat.AddPoint(x3, y3);
    }

    private static int Steps(double s) => s >= MaxStepsPerCurve ? MaxStepsPerCurve : Math.Max(1, (int)Math.Ceiling(s));
}
