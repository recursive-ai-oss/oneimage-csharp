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
}
