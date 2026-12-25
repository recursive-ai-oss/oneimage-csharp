using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace OneImage.Drawing;

/// <summary>Per-call working memory for rasterizing and painting one tile; pooled so a render allocates nothing per tile.</summary>
internal sealed class RasterScratch
{
    private static readonly ConcurrentBag<RasterScratch> Pool = [];

    /// <summary>Lets go of every idle scratch.</summary>
    public static void Trim() => Pool.Clear();

    /// <summary>Coverage accumulation in fixed point (see <see cref="TileRasterizer.One"/>): one row of Tile.Size + 2 cells per tile row.</summary>
    public readonly long[] Accum = new long[(Tile.Size + 2) * Tile.Size];

    /// <summary>Final coverage 0..1, Tile.Size cells per row. Only the span of each row listed in <see cref="SpanStart"/>/<see cref="SpanEnd"/> is meaningful.</summary>
    public readonly float[] Coverage = new float[Tile.Size * Tile.Size];

    public readonly int[] SpanStart = new int[Tile.Size];
    public readonly int[] SpanEnd = new int[Tile.Size];

    // The first and last accumulator cell an edge touched in each row (RowMax is -1 for a row nothing touched), so only that part is read and cleared again.
    public readonly int[] RowMin = new int[Tile.Size];
    public readonly int[] RowMax = new int[Tile.Size];

    // Accum is all zero between uses; this is set while it may not be (a use that was cut short), and the next use clears it whole.
    public bool AccumUnclean;

    /// <summary>Stops the rasterizing of a tile with very many edges; cleared when the scratch is returned.</summary>
    public CancellationToken Cancel;

    /// <summary>The run of fills being computed together (see <c>FillNode</c>).</summary>
    public readonly List<FillNode> Layers = new(8);

    public Crossing[] Crossings = new Crossing[256];
    public int CrossingCount;

    // Row buffers for the general blend path: backdrop, overlay and result in working format (up to 4 floats per pixel).
    public readonly float[] Back = new float[Tile.Size * 4];
    public readonly float[] Over = new float[Tile.Size * 4];
    public readonly float[] Result = new float[Tile.Size * 4];
    public readonly float[] BrushRow = new float[Tile.Size * 4];
    public readonly float[] Straight = new float[Tile.Size * 4];

    // One decoded run of 8-bit pixels as straight floats (linear-light fills).
    public readonly byte[] LinearBytes = new byte[Tile.Size * 16];

    // The scratch a thread used last is kept for that thread: tile workers rent and return in a tight loop, and a shared bag
    // would make them contend on its lock for every tile. Scratch returned while the slot is taken goes to the shared bag.
    [ThreadStatic]
    private static RasterScratch? t_own;

    public static RasterScratch Rent()
    {
        RasterScratch? s = t_own;
        if (s is not null)
        {
            t_own = null;
            return s;
        }

        return Pool.TryTake(out s) ? s : new RasterScratch();
    }

    public static void Return(RasterScratch s)
    {
        s.Cancel = default;
        if (t_own is null)
        {
            t_own = s;
        }
        else
        {
            Pool.Add(s);
        }
    }

    // Sub-scanline samples of a union-coverage tile (see TileRasterizer.UnionAntialiased): the edges that touch each pixel row,
    // and the crossings of one sub-scanline.
    public int[] UnionRowStart = new int[Tile.Size + 2];
    public int[] UnionEntries = [];
    public double[] UnionX = new double[64];
    public int[] UnionDir = new int[64];

    public readonly record struct Crossing(int Row, double X, int Dir);
}

/// <summary>
/// Turns the edges of one tile row into per-pixel coverage for one 128×128 tile.
/// <para>
/// <b>Anti-aliased coverage</b> is exact area: each edge adds, to the cells it passes through, the signed area to the right of
/// it inside that pixel (the signed-area accumulation of font-rs and stb_truetype). A running sum along the row then gives the
/// signed winding-weighted area covered. Non-zero takes <c>min(|sum|, 1)</c>; even-odd folds the sum into a triangle wave of
/// period 2. This is exact for shapes whose edges do not overlap inside one pixel; where edges of opposite winding cross in a
/// single pixel the signed areas cancel, which slightly under-covers that pixel. Sums closer than 1/1024 to 0 or 1 snap to
/// them so rounding never leaves faint speckles.
/// </para>
/// <para>
/// <b>Translation invariance.</b> Edges are relative to the path's own integer origin (see <see cref="Raster"/>), and everything
/// that decides a pixel's value is computed from those relative numbers: where an edge crosses a row boundary, which cell it
/// enters, the fraction of a cell it covers. The tile only contributes whole numbers (which relative row and column its first
/// pixel is), and nothing is cut at a tile border. The area a cell receives is rounded to a multiple of 2⁻²⁴ before it is
/// added to the row's integer accumulator, so the order and grouping of the additions cannot matter either. Hence a path moved
/// by whole pixels paints exactly the same coverage, whichever tiles and columns it lands on.
/// </para>
/// <para>
/// <b>Aliased coverage</b> samples the shape at pixel centers: a pixel is inside when the point (x + 0.5, y + 0.5) is, with the
/// scanline's edge crossings counted by the chosen rule; the result is 0 or 1.
/// </para>
/// </summary>
internal static partial class TileRasterizer
{
    private const float Snap = 1f / 1024f;

    /// <summary>Fixed-point unit of the anti-aliased accumulator: a fully covered pixel adds up to this value.</summary>
    internal const long One = 1L << 24;

    private const long SnapFixed = One / 1024;
    private static readonly CrossingComparer Comparer = new();

    /// <summary>Computes coverage for tile (tx, ty), whose valid size is <paramref name="tw"/>×<paramref name="th"/>. Returns false when no pixel has coverage.</summary>
    public static bool Rasterize(Raster raster, int tx, int ty, int tw, int th, RasterScratch s, bool antialias, IntersectionRule rule)
    {
        ReadOnlySpan<int> items = raster.RowEdges(ty);
        if (items.Length == 0)
        {
            return false;
        }

        // Relative column/row of the path's origin inside this tile: whole numbers, the only way the tile enters the arithmetic.
        double kx = raster.OriginX - (tx << Tile.Shift), ky = raster.OriginY - (ty << Tile.Shift);
        if (antialias && rule == IntersectionRule.NonZero && raster.UnionCoverage)
        {
            return UnionAntialiased(raster.Edges, items, kx, ky, tw, th, s);
        }

        return antialias ? Antialiased(raster.Edges, items, kx, ky, tw, th, s, rule) : Aliased(raster.Edges, items, kx, ky, tw, th, s, rule);
    }

    /// <summary>
    /// Multiplies the coverage already in <paramref name="s"/> by the coverage of a clip raster for the same tile and narrows each
    /// row's span to where both are non-zero. Returns false when no pixel keeps any coverage.
    /// </summary>
    public static bool ApplyClip(Raster clip, int tx, int ty, int tw, int th, RasterScratch s, bool antialias, IntersectionRule rule)
    {
        RasterScratch c = RasterScratch.Rent();
        c.Cancel = s.Cancel;
        try
        {
            if (!Rasterize(clip, tx, ty, tw, th, c, antialias, rule))
            {
                return false;
            }

            bool any = false;
            for (int r = 0; r < th; r++)
            {
                int a = Math.Max(s.SpanStart[r], c.SpanStart[r]);
                int b = Math.Min(s.SpanEnd[r], c.SpanEnd[r]);
                if (a >= b || s.SpanStart[r] >= s.SpanEnd[r] || c.SpanStart[r] >= c.SpanEnd[r])
                {
                    s.SpanStart[r] = 0;
                    s.SpanEnd[r] = 0;
                    continue;
                }

                Span<float> cov = s.Coverage.AsSpan((r * Tile.Size) + a, b - a);
                ReadOnlySpan<float> cc = c.Coverage.AsSpan((r * Tile.Size) + a, b - a);
                for (int x = 0; x < cov.Length; x++)
                {
                    cov[x] *= cc[x];
                }

                s.SpanStart[r] = a;
                s.SpanEnd[r] = b;
                any = true;
            }

            return any;
        }
        finally
        {
            RasterScratch.Return(c);
        }
    }

    private static bool Antialiased(ReadOnlySpan<Edge> edges, ReadOnlySpan<int> items, double kx, double ky, int tw, int th, RasterScratch s, IntersectionRule rule)
    {
        const int stride = Tile.Size + 2;
        if (s.AccumUnclean)
        {
            Array.Clear(s.Accum);
        }

        s.AccumUnclean = true;
        Array.Fill(s.RowMin, int.MaxValue, 0, th);
        Array.Fill(s.RowMax, -1, 0, th);
        int ticks = 0;
        foreach (int index in items)
        {
            if ((++ticks & 0x3FF) == 0)
            {
                s.Cancel.ThrowIfCancellationRequested();
            }

            ref readonly Edge e = ref edges[index];
            if ((double)Math.Min(e.X0, e.X1) + kx >= tw)
            {
                continue; // entirely right of the tile: no effect on it
            }

            Accumulate(s, in e, kx, ky, tw, th);
        }

        bool any = false;
        for (int r = 0; r < th; r++)
        {
            s.SpanStart[r] = 0;
            s.SpanEnd[r] = 0;
            if (s.RowMax[r] < 0)
            {
                continue;
            }

            // Cells left of the first touched one are zero, so the running sum is 0 and the coverage 0 there; right of the last
            // touched one the sum no longer changes, so the coverage is constant. Only the touched cells are summed.
            int from = s.RowMin[r];
            int to = Math.Min(s.RowMax[r] + 1, tw);
            Span<long> accRow = s.Accum.AsSpan(r * stride, stride);
            Span<float> cov = s.Coverage.AsSpan(r * Tile.Size, tw);
            long sum = 0;
            int first = -1, last = -1;
            // Cells nobody added to keep the running sum, so a run of them has one coverage: it is computed where the sum changes
            // and written across the run (the interior of a shape is mostly such runs).
            float cur = 0f;
            for (int x = from; x < to;)
            {
                long a = accRow[x];
                if (a != 0)
                {
                    sum += a;
                    cur = CoverageOf(sum, rule);
                }

                int end = x + 1;
                while (end < to && accRow[end] == 0)
                {
                    end++;
                }

                if (end == x + 1)
                {
                    cov[x] = cur;
                }
                else
                {
                    cov[x..end].Fill(cur);
                }

                if (cur > 0f)
                {
                    if (first < 0)
                    {
                        first = x;
                    }

                    last = end - 1;
                }

                x = end;
            }

            if (to < tw)
            {
                float c = CoverageOf(sum, rule);
                if (c > 0f)
                {
                    cov[to..].Fill(c);
                    if (first < 0)
                    {
                        first = to;
                    }

                    last = tw - 1;
                }
            }

            // Leave the accumulator zero for the next edge set.
            accRow[from..to].Clear();
            if (first >= 0)
            {
                s.SpanStart[r] = first;
                s.SpanEnd[r] = last + 1;
                any = true;
            }
        }

        s.AccumUnclean = false;
        return any;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float CoverageOf(long sum, IntersectionRule rule)
    {
        long a = sum < 0 ? -sum : sum;
        long c;
        if (rule == IntersectionRule.NonZero)
        {
            c = a > One ? One : a;
        }
        else
        {
            a &= (2 * One) - 1;
            c = a > One ? (2 * One) - a : a;
        }

        if (c < SnapFixed)
        {
            return 0f;
        }

        return c > One - SnapFixed ? 1f : (float)c * (1f / One);
    }

    // Math.Clamp without its argument check; lo <= hi always holds here.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;

    // Adds one edge to the accumulator. The edge is in the path's relative coordinates; (kx, ky) is the relative column and row of
    // the tile's first pixel, negated: relative cell c is tile column c + kx, relative row j is tile row j + ky.
    private static void Accumulate(RasterScratch s, in Edge e, double kx, double ky, int tw, int th)
    {
        double x0 = e.X0, y0 = e.Y0, x1 = e.X1, y1 = e.Y1;
        long dir = 1;
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            dir = -1;
        }

        if (y0 == y1)
        {
            return;
        }

        double rowLo = Math.Max(0.0, Math.Floor(y0) + ky), rowHi = Math.Min(th - 1, Math.Ceiling(y1) - 1 + ky);
        if (rowLo > rowHi)
        {
            return;
        }

        double xmin = Math.Min(x0, x1), xmax = Math.Max(x0, x1);
        const int stride = Tile.Size + 2;
        double cTile0 = -kx;
        double cTileEnd = cTile0 + tw - 1;
        // An edge whose cells all lie left of the tile only adds its winding to the start of each row it spans, so the slope and
        // the crossing positions are never needed. (Every crossing is within [xmin, xmax], so no cell reaches past floor(xmax) + 1.)
        bool leftOfTile = Math.Floor(xmax) + 1 < cTile0;
        double slope = leftOfTile ? 0.0 : (x1 - x0) / (y1 - y0);
        long[] acc = s.Accum;
        int rEnd = (int)rowHi;
        // Where the edge leaves a row is where it enters the next one, from the same expression, so it is computed once.
        double carry = 0;
        bool haveCarry = false;
        for (int r = (int)rowLo; r <= rEnd; r++)
        {
            // The piece of the edge inside relative row j, with x taken from the edge's own line at the row borders.
            double j = r - ky;
            double top = j > y0 ? j : y0, bot = j + 1 < y1 ? j + 1 : y1;
            double dy = bot - top;
            bool exact = true;
            if (!(dy > 0))
            {
                haveCarry = false;
                // Rows this far from the origin (beyond 2^53) cannot be told apart: an edge that spans the row covers all of it.
                if (j + 1 == j && y0 <= j && y1 >= j)
                {
                    dy = 1;
                    bot = top;
                    exact = false;
                }
                else
                {
                    continue;
                }
            }

            if (leftOfTile)
            {
                acc[r * stride] += dir * (long)Math.Floor((dy * One) + 0.5);
                s.RowMin[r] = 0;
                if (s.RowMax[r] < 0)
                {
                    s.RowMax[r] = 0;
                }

                continue;
            }

            double xa, xb;
            if (haveCarry)
            {
                xa = carry;
            }
            else
            {
                xa = top == y0 ? x0 : Clamp(x0 + ((top - y0) * slope), xmin, xmax);
            }

            if (bot == y1)
            {
                xb = x1;
            }
            else
            {
                xb = Clamp(x0 + ((bot - y0) * slope), xmin, xmax);
            }

            carry = xb;
            haveCarry = exact;
            double xl = xa < xb ? xa : xb, xr = xa < xb ? xb : xa;
            double cl = Math.Floor(xl), cr = Math.Floor(xr);
            if (cl > cTileEnd)
            {
                continue; // right of the tile
            }

            long qFull = dir * (long)Math.Floor((dy * One) + 0.5);
            int o = r * stride;
            double inv = xr > xl ? 1.0 / (xr - xl) : 0.0;
            double last = cr + 1;
            int tMin, tMax;
            if (last < cTile0)
            {
                // Left of the tile: only its total (the winding it starts the row with) matters.
                acc[o] += qFull;
                tMin = 0;
                tMax = 0;
            }
            else
            {
                double cs = cl > cTile0 ? cl : cTile0;
                double ce = last < cTileEnd ? last : cTileEnd;
                long prev = 0;
                int t0 = (int)Math.Clamp(cs + kx, 0.0, tw - 1);
                int count = ce >= cs ? (int)Math.Min(ce - cs, tw - 1 - t0) : 0;
                for (int step = 0; step <= count; step++)
                {
                    double c = cs + step;
                    long q;
                    if (c >= last)
                    {
                        q = qFull;
                    }
                    else
                    {
                        double area;
                        if (c > cl && c < cr)
                        {
                            // A column the piece crosses completely: the part left of it counts fully and the part inside it is
                            // the integral of 1 - (x - c) over a whole cell, 1/2 exactly (the general formula below, simplified).
                            area = ((c - xl) + 0.5) * inv;
                            if (area > 1.0)
                            {
                                area = 1.0;
                            }
                        }
                        else if (inv == 0.0)
                        {
                            area = (cl + 1) - xl; // vertical piece: only its own cell has partial cover
                        }
                        else
                        {
                            // Average over the piece of the column's coverage clamp(c + 1 - x, 0, 1): the part left of the
                            // column counts fully, the part inside it by the integral of 1 - (x - c).
                            double left = Math.Min(xr, c) - xl;
                            if (left < 0)
                            {
                                left = 0;
                            }

                            double u = xl > c ? xl : c, v = xr < c + 1 ? xr : c + 1;
                            double mid = 0;
                            if (v > u)
                            {
                                double tu = u - c, tv = v - c;
                                mid = (tv - (tv * tv * 0.5)) - (tu - (tu * tu * 0.5));
                            }

                            area = (left + mid) * inv;
                            if (area > 1.0)
                            {
                                area = 1.0;
                            }
                        }

                        q = dir * (long)Math.Floor((dy * area * One) + 0.5);
                    }

                    acc[o + t0 + step] += q - prev;
                    prev = q;
                }

                tMin = t0;
                tMax = t0 + count;
            }

            if (tMin < s.RowMin[r])
            {
                s.RowMin[r] = tMin;
            }

            if (tMax > s.RowMax[r])
            {
                s.RowMax[r] = tMax;
            }
        }
    }

    private static bool Aliased(ReadOnlySpan<Edge> edges, ReadOnlySpan<int> items, double kx, double ky, int tw, int th, RasterScratch s, IntersectionRule rule)
    {
        s.CrossingCount = 0;
        int ticks = 0;
        foreach (int index in items)
        {
            if ((++ticks & 0x3FF) == 0)
            {
                s.Cancel.ThrowIfCancellationRequested();
            }

            ref readonly Edge e = ref edges[index];
            double ylo = Math.Min(e.Y0, e.Y1), yhi = Math.Max(e.Y0, e.Y1);
            // Relative rows j whose center j + 0.5 lies in [ylo, yhi), as tile rows j + ky.
            double rLo = Math.Max(0.0, Math.Ceiling(ylo - 0.5) + ky), rHi = Math.Min(th - 1, Math.Ceiling(yhi - 0.5) - 1 + ky);
            if (rLo > rHi)
            {
                continue;
            }

            double dxdy = ((double)e.X1 - e.X0) / ((double)e.Y1 - e.Y0);
            int dir = e.Y1 > e.Y0 ? 1 : -1;
            int rEnd = (int)rHi;
            for (int r = (int)rLo; r <= rEnd; r++)
            {
                double yc = (r - ky) + 0.5;
                double x = e.X0 + ((yc - e.Y0) * dxdy);
                if (s.CrossingCount == s.Crossings.Length)
                {
                    Array.Resize(ref s.Crossings, s.Crossings.Length * 2);
                }

                s.Crossings[s.CrossingCount++] = new RasterScratch.Crossing(r, x, dir);
            }
        }

        Array.Clear(s.SpanStart, 0, th);
        Array.Clear(s.SpanEnd, 0, th);
        if (s.CrossingCount == 0)
        {
            return false;
        }

        Array.Sort(s.Crossings, 0, s.CrossingCount, Comparer);
        bool any = false;
        int i = 0;
        while (i < s.CrossingCount)
        {
            int row = s.Crossings[i].Row;
            int j = i;
            while (j < s.CrossingCount && s.Crossings[j].Row == row)
            {
                j++;
            }

            Span<float> cov = s.Coverage.AsSpan(row * Tile.Size, tw);
            cov.Clear();
            int first = int.MaxValue, last = -1;
            int winding = 0;
            for (int k = i; k < j; k++)
            {
                winding += s.Crossings[k].Dir;
                bool inside = rule == IntersectionRule.NonZero ? winding != 0 : (winding & 1) != 0;
                if (!inside)
                {
                    continue;
                }

                // Pixels whose center x + 0.5 lies in [xa, xb).
                int a = PixelOf(s.Crossings[k].X, kx, tw);
                // Edges right of the image were dropped, so after the last crossing an inside run goes on to the tile end.
                int b = k + 1 < j ? PixelOf(s.Crossings[k + 1].X, kx, tw) : tw;
                if (a < b)
                {
                    cov[a..b].Fill(1f);
                    first = Math.Min(first, a);
                    last = Math.Max(last, b);
                }
            }

            if (last > 0)
            {
                s.SpanStart[row] = first;
                s.SpanEnd[row] = last;
                any = true;
            }

            i = j;
        }

        return any;
    }

    // First tile column whose center lies at or right of the relative position x, clamped to [0, tw].
    private static int PixelOf(double x, double kx, int tw)
    {
        double p = Math.Ceiling(x - 0.5) + kx;
        return p <= 0 ? 0 : p >= tw ? tw : (int)p;
    }

    private sealed class CrossingComparer : IComparer<RasterScratch.Crossing>
    {
        public int Compare(RasterScratch.Crossing a, RasterScratch.Crossing b) =>
            a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.X.CompareTo(b.X);
    }
}
