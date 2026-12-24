using System.Numerics;

namespace OneImage.Drawing;

/// <summary>
/// A cheap estimate of what filling or stroking a path costs, taken from the path alone before anything is flattened, stroked or
/// dashed, so a document can add up its drawing work and refuse it early. It walks the control points once and allocates nothing.
/// <para>
/// The unit is about one pixel row crossed by one edge of a fill. A fill counts one per segment plus the rows the segment
/// crosses. A stroke has two sides, and its overlapping outline takes several times as long per row as a fill, so its rows count
/// <see cref="StrokeRowCost"/> times; a dash adds its own end edges.
/// </para>
/// </summary>
internal static class PathWork
{
    /// <summary>What a pixel row of a stroke's side costs in rows of a fill.</summary>
    public const int StrokeRowCost = 4;

    private const double Max = long.MaxValue / 4;

    /// <summary>
    /// Estimates the work of one fill (<paramref name="strokeWidth"/> 0) or one stroke (width above 0) of <paramref name="path"/>.
    /// A shape that is filled and stroked is the sum of two calls. <paramref name="dash"/> is the pen's pattern (empty for a solid
    /// line) and is ignored by a fill. <paramref name="height"/> is the height of the image drawn on; rows outside it are not
    /// counted (0 or less counts them all). Dashes are counted over the whole path. The result saturates and is never negative.
    /// </summary>
    public static long Estimate(Path path, Matrix3x2 transform, int height, float strokeWidth = 0f, ReadOnlySpan<float> dash = default)
    {
        bool stroke = strokeWidth > 0;
        double dashesPerUnit = 0, onFraction = 1;
        if (stroke && !dash.IsEmpty)
        {
            double sum = 0, on = 0;
            int n = dash.Length % 2 == 1 ? dash.Length * 2 : dash.Length;
            for (int i = 0; i < n; i++)
            {
                double v = dash[i % dash.Length];
                sum += v;
                if ((i & 1) == 0)
                {
                    on += v;
                }
            }

            if (sum > 0)
            {
                dashesPerUnit = (n / 2) / sum;
                onFraction = on / sum;
            }
        }

        double scaleY = Math.Sqrt(((double)transform.M12 * transform.M12) + ((double)transform.M22 * transform.M22));
        double limit = height > 0 ? height : double.PositiveInfinity;
        double segments = 0, rows = 0, length = 0;
        float[] coords = path.Coords;
        double x = 0, y = 0, dy = 0, startX = 0, startY = 0, startDy = 0;
        int c = 0;
        foreach (byte verb in path.Verbs)
        {
            int points = Path.CoordCount(verb) / 2;
            if ((Verb)verb == Verb.Move)
            {
                x = startX = coords[c];
                y = startY = coords[c + 1];
                dy = startDy = (x * transform.M12) + (y * transform.M22) + transform.M32;
                c += 2;
                continue;
            }

            if ((Verb)verb == Verb.Close)
            {
                Leg(startX, startY, startDy);
                segments++;
                continue;
            }

            // A curve is measured along its control polygon, which is never shorter than the curve.
            double before = segments;
            for (int i = 0; i < points; i++, c += 2)
            {
                double nx = coords[c], ny = coords[c + 1];
                Leg(nx, ny, (nx * transform.M12) + (ny * transform.M22) + transform.M32);
            }

            segments = before + (points == 1 ? 1 : 8 * points);
        }

        double work;
        if (stroke)
        {
            double dashes = length * dashesPerUnit;
            double endRows = 2 * Math.Min(strokeWidth * scaleY, limit) + 2;
            work = segments + dashes + (StrokeRowCost * ((2 * rows * onFraction) + ((dashesPerUnit > 0 ? dashes : segments) * endRows)));
        }
        else
        {
            work = segments + rows;
        }

        return work >= 0 && work < Max ? (long)work : (long)Max;

        void Leg(double nx, double ny, double nextDy)
        {
            if (dashesPerUnit > 0)
            {
                length += Math.Sqrt(((nx - x) * (nx - x)) + ((ny - y) * (ny - y)));
            }

            double a = Math.Clamp(dy, 0, limit), b = Math.Clamp(nextDy, 0, limit);
            rows += Math.Abs(b - a);
            x = nx;
            y = ny;
            dy = nextDy;
        }
    }

    private const int MaxBands = 128;

    /// <summary>
    /// An upper estimate of the pixels a fill of one closed contour covers inside the rectangle (0, 0, width, height).
    /// <paramref name="points"/> are x, y pairs in pixels (control points stand for their curve). A shape's bounding box says little
    /// about it (a thin diagonal fills almost none of its box), so two tighter bounds are taken and the smaller one returned: the
    /// triangles fanned from the first point, which is exact for convex shapes, and the leftmost to rightmost extent within each of
    /// up to 128 horizontal bands, which follows thin curved shapes.
    /// </summary>
    public static double Covered(ReadOnlySpan<double> points, double width, double height)
    {
        int n = points.Length / 2;
        if (n < 3)
        {
            return 0;
        }

        double x0 = points[0], y0 = points[1], minX = x0, maxX = x0, minY = y0, maxY = y0, fan = 0;
        for (int i = 1; i < n; i++)
        {
            double x = points[2 * i], y = points[(2 * i) + 1];
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
            if (i + 1 < n)
            {
                fan += Math.Abs(((x - x0) * (points[(2 * i) + 3] - y0)) - ((points[(2 * i) + 2] - x0) * (y - y0))) / 2;
            }
        }

        double left = Math.Max(minX, 0), right = Math.Min(maxX, width), top = Math.Max(minY, 0), bottom = Math.Min(maxY, height);
        if (!(right > left && bottom > top))
        {
            return 0;
        }

        double box = (right - left) * (bottom - top);
        if (!(fan * 8 > box) || fan <= 4096)
        {
            return fan >= 0 && fan < box ? fan : box;
        }

        // Fewer bands for a very long contour, so that estimating stays far cheaper than drawing.
        int bands = (int)Math.Clamp(Math.Min((bottom - top) / 2, 1_000_000 / n), 1, MaxBands);
        double h = (bottom - top) / bands;
        Span<double> low = stackalloc double[MaxBands];
        Span<double> high = stackalloc double[MaxBands];
        low[..bands].Fill(double.MaxValue);
        high[..bands].Fill(double.MinValue);
        double ax = points[(2 * n) - 2], ay = points[(2 * n) - 1];
        for (int i = 0; i < n; i++)
        {
            double bx = points[2 * i], by = points[(2 * i) + 1];
            double from = Math.Max(Math.Min(ay, by), top), to = Math.Min(Math.Max(ay, by), bottom);
            if (from <= to)
            {
                double slope = by == ay ? 0 : (bx - ax) / (by - ay);
                int last = (int)Math.Clamp((to - top) / h, 0, bands - 1);
                for (int b = (int)Math.Clamp((from - top) / h, 0, bands - 1); b <= last; b++)
                {
                    double u = by == ay ? ax : ax + ((Math.Max(from, top + (b * h)) - ay) * slope);
                    double v = by == ay ? bx : ax + ((Math.Min(to, top + ((b + 1) * h)) - ay) * slope);
                    low[b] = Math.Min(low[b], Math.Min(u, v));
                    high[b] = Math.Max(high[b], Math.Max(u, v));
                }
            }

            (ax, ay) = (bx, by);
        }

        double spans = 0;
        for (int b = 0; b < bands; b++)
        {
            spans += Math.Max(0, Math.Min(high[b], right) - Math.Max(low[b], left)) * h;
        }

        double best = Math.Min(spans, Math.Min(fan, box));
        return best >= 0 ? best : box;
    }

    /// <summary><see cref="Covered(ReadOnlySpan{double}, double, double)"/> summed over the contours of a path, as seen through <paramref name="transform"/>.</summary>
    public static double Covered(Path path, Matrix3x2 transform, double width, double height)
    {
        float[] coords = path.Coords;
        double[] points = System.Buffers.ArrayPool<double>.Shared.Rent(Math.Max(coords.Length, 2));
        double total = 0;
        int n = 0, c = 0;
        foreach (byte verb in path.Verbs)
        {
            if ((Verb)verb == Verb.Move)
            {
                total += Covered(points.AsSpan(0, n), width, height);
                n = 0;
            }

            for (int i = Path.CoordCount(verb); i > 0; i -= 2, c += 2)
            {
                double x = coords[c], y = coords[c + 1];
                points[n++] = (x * transform.M11) + (y * transform.M21) + transform.M31;
                points[n++] = (x * transform.M12) + (y * transform.M22) + transform.M32;
            }
        }

        total += Covered(points.AsSpan(0, n), width, height);
        System.Buffers.ArrayPool<double>.Shared.Return(points);
        return total;
    }
}
