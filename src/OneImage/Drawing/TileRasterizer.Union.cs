namespace OneImage.Drawing;

internal static partial class TileRasterizer
{
    // Horizontal samples per pixel row. The coverage of a pixel is the mean over its sub-scanlines of the exact length of the
    // pixel that the union of the contours covers on that line, so edges that lie on top of each other count once, and
    // quantization only affects the vertical position of near-horizontal edges (steps of 1/16).
    private const int SubScanlines = 16;

    // Entries (an edge listed for a pixel row it touches) held at once; a tile with more is done in bands of rows.
    private const int MaxBandEntries = 1 << 22;

    /// <summary>
    /// Non-zero anti-aliased coverage of a path whose contours overlap heavily (see <see cref="Path.UnionCoverage"/>), without
    /// merging them first. Each pixel row is cut by <see cref="SubScanlines"/> horizontal lines; on each line the crossings of the
    /// edges are sorted, the stretches with non-zero winding are the union of the contours, and each stretch adds its exact length
    /// within every pixel it covers. The work is proportional to the edges times the sub-scanlines they cross, however many
    /// contours overlap, which is what the sum of signed areas in <see cref="Antialiased"/> cannot offer: it adds the partial
    /// coverage of overlapping edges at an edge pixel and so comes out too dark there.
    /// </summary>
    private static bool UnionAntialiased(ReadOnlySpan<Edge> edges, ReadOnlySpan<int> items, double kx, double ky, int tw, int th, RasterScratch s)
    {
        Array.Clear(s.SpanStart, 0, th);
        Array.Clear(s.SpanEnd, 0, th);

        // How many edges touch each pixel row (the rows holding at least one sample line of the edge).
        int[] rowStart = s.UnionRowStart;
        Array.Clear(rowStart, 0, th + 2);
        foreach (int index in items)
        {
            ref readonly Edge e = ref edges[index];
            if (RowsOf(in e, kx, ky, tw, th, out int r0, out int r1))
            {
                for (int r = r0; r <= r1; r++)
                {
                    rowStart[r + 1]++;
                }
            }
        }

        bool any = false;
        int band = 0;
        while (band < th)
        {
            // The rows of this band: as many as fit the entry budget, at least one.
            int bandEnd = band;
            long total = 0;
            while (bandEnd < th && (bandEnd == band || total + rowStart[bandEnd + 1] <= MaxBandEntries))
            {
                total += rowStart[bandEnd + 1];
                bandEnd++;
            }

            if (total > 0)
            {
                any |= BandCoverage(edges, items, kx, ky, tw, th, s, band, bandEnd, (int)total);
            }

            band = bandEnd;
        }

        return any;
    }

    // The pixel rows an edge has sample lines in, clipped to the tile. False when the edge is right of the tile or has none.
    private static bool RowsOf(in Edge e, double kx, double ky, int tw, int th, out int r0, out int r1)
    {
        r0 = 0;
        r1 = -1;
        if ((double)Math.Min(e.X0, e.X1) + kx >= tw)
        {
            return false; // entirely right of the tile: no effect on it
        }

        double lo = Math.Min(e.Y0, e.Y1), hi = Math.Max(e.Y0, e.Y1);
        double rLo = Math.Max(0.0, Math.Floor(lo) + ky), rHi = Math.Min(th - 1, Math.Ceiling(hi) - 1 + ky);
        if (rLo > rHi)
        {
            return false;
        }

        r0 = (int)rLo;
        r1 = (int)rHi;
        return true;
    }

    private static bool BandCoverage(ReadOnlySpan<Edge> edges, ReadOnlySpan<int> items, double kx, double ky, int tw, int th, RasterScratch s, int band, int bandEnd, int total)
    {
        // UnionRowStart[r + 1] holds the number of edges that touch row r. The band's rows get consecutive stretches of one array.
        int[] rowStart = s.UnionRowStart;
        if (s.UnionEntries.Length < total)
        {
            s.UnionEntries = new int[Math.Max(total, Math.Min(MaxBandEntries, Math.Max(256, s.UnionEntries.Length * 2)))];
        }

        int[] entries = s.UnionEntries;
        Span<int> fill = stackalloc int[Tile.Size + 1];
        int offset = 0;
        for (int r = band; r < bandEnd; r++)
        {
            fill[r - band] = offset;
            offset += rowStart[r + 1];
        }

        fill[bandEnd - band] = offset;
        Span<int> next = stackalloc int[Tile.Size];
        fill[..(bandEnd - band)].CopyTo(next);
        foreach (int index in items)
        {
            ref readonly Edge e = ref edges[index];
            if (RowsOf(in e, kx, ky, tw, th, out int r0, out int r1))
            {
                for (int r = Math.Max(r0, band); r <= Math.Min(r1, bandEnd - 1); r++)
                {
                    entries[next[r - band]++] = index;
                }
            }
        }

        bool any = false;
        for (int r = band; r < bandEnd; r++)
        {
            ReadOnlySpan<int> row = entries.AsSpan(fill[r - band], fill[r - band + 1] - fill[r - band]);
            if (row.Length == 0)
            {
                continue;
            }

            Span<float> cov = s.Coverage.AsSpan(r * Tile.Size, tw);
            cov.Clear();
            bool touched = false;
            for (int k = 0; k < SubScanlines; k++)
            {
                // Sample height in the path's relative rows: a whole row number plus the sub-scanline's offset.
                s.Cancel.ThrowIfCancellationRequested();
                double y = (r - ky) + ((k + 0.5) * (1.0 / SubScanlines));
                touched |= SubScanline(edges, row, kx, tw, y, cov, s);
            }

            if (!touched)
            {
                continue;
            }

            int first = -1, last = -1;
            for (int x = 0; x < tw; x++)
            {
                float c = cov[x];
                if (c < Snap)
                {
                    c = 0f;
                }
                else if (c > 1f - Snap)
                {
                    c = 1f;
                }

                cov[x] = c;
                if (c > 0f)
                {
                    if (first < 0)
                    {
                        first = x;
                    }

                    last = x;
                }
            }

            if (first >= 0)
            {
                s.SpanStart[r] = first;
                s.SpanEnd[r] = last + 1;
                any = true;
            }
        }

        return any;
    }

    // Adds the stretches with non-zero winding on the line at tile-local height y to the row's coverage. Returns whether any edge crossed it.
    private static bool SubScanline(ReadOnlySpan<Edge> edges, ReadOnlySpan<int> row, double kx, int tw, double y, Span<float> cov, RasterScratch s)
    {
        int n = 0;
        double[] xs = s.UnionX;
        int[] dirs = s.UnionDir;
        foreach (int index in row)
        {
            ref readonly Edge e = ref edges[index];
            double ya = e.Y0, yb = e.Y1;
            int dir = 1;
            if (yb < ya)
            {
                (ya, yb) = (yb, ya);
                dir = -1;
            }

            // Half-open, so a vertex shared by two edges is crossed exactly once.
            if (y < ya || y >= yb)
            {
                continue;
            }

            if (n == xs.Length)
            {
                Array.Resize(ref s.UnionX, n * 2);
                Array.Resize(ref s.UnionDir, n * 2);
                xs = s.UnionX;
                dirs = s.UnionDir;
            }

            double x0 = dir > 0 ? e.X0 : e.X1, x1 = dir > 0 ? e.X1 : e.X0;
            xs[n] = x0 + ((y - ya) * ((x1 - x0) / (yb - ya)));
            dirs[n] = dir;
            n++;
        }

        if (n == 0)
        {
            return false;
        }

        if (n > 1)
        {
            Array.Sort(xs, dirs, 0, n);
        }

        int winding = 0;
        double start = 0;
        for (int j = 0; j < n; j++)
        {
            int before = winding;
            winding += dirs[j];
            if (before == 0 && winding != 0)
            {
                start = xs[j];
            }
            else if (before != 0 && winding == 0)
            {
                AddStretch(cov, start, xs[j], kx, tw);
            }
        }

        if (winding != 0)
        {
            // Edges right of the image were dropped, so a stretch that is still open goes on to the end of the tile.
            AddStretch(cov, start, double.MaxValue, kx, tw);
        }

        return true;
    }

    // Adds (b - a) per pixel covered, in 1/SubScanlines units, for the stretch [a, b) of one sub-scanline. a and b are in the
    // path's relative coordinates; relative cell c is tile column c + kx. Fractions are taken within relative cells, so they do
    // not depend on where the tile border falls.
    private static void AddStretch(Span<float> cov, double a, double b, double kx, int tw)
    {
        const double w = 1.0 / SubScanlines;
        double lo = -kx, hi = tw - kx;
        if (a < lo)
        {
            a = lo;
        }

        if (b > hi)
        {
            b = hi;
        }

        if (!(b > a))
        {
            return;
        }

        double fa = Math.Floor(a), fb = Math.Floor(b);
        int ia = (int)Math.Clamp(fa + kx, 0.0, tw - 1), ib = (int)Math.Clamp(fb + kx, 0.0, tw);
        if (ia == ib)
        {
            cov[ia] += (float)((b - a) * w);
            return;
        }

        cov[ia] += (float)((fa + 1 - a) * w);
        for (int x = ia + 1; x < ib; x++)
        {
            cov[x] += (float)w;
        }

        if (ib < tw)
        {
            cov[ib] += (float)((b - fb) * w);
        }
    }
}
