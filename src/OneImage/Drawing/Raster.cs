using System.Numerics;

namespace OneImage.Drawing;

/// <summary>One straight edge, in pixels relative to the owning <see cref="Raster"/>'s integer origin (see <see cref="Raster.OriginX"/>).</summary>
internal struct Edge
{
    public float X0;
    public float Y0;
    public float X1;
    public float Y1;
}

/// <summary>
/// A path prepared for rasterizing into an image of a fixed size: flattened, clipped to the image and sorted into buckets by
/// tile row. Immutable once built, so every tile can read it from any thread.
/// <para>
/// Edges are stored relative to an integer origin that travels with the path, and are not cut at the image: a tile works out
/// its own rows and columns from them. Moving a path by whole pixels therefore changes only the origin, never an edge, which is
/// what makes the pixels it paints identical wherever it sits (see <c>TileRasterizer</c>). Edges entirely above, below or right
/// of the image are dropped (they cannot change a pixel inside it); edges left of it are kept, because they set the winding for
/// everything to their right.
/// </para>
/// </summary>
internal sealed class Raster
{
    private const int MaxEdges = 1 << 25;
    private const long MaxBucketEntries = 1L << 25;

    // A few rasters per thread are kept for the next scoped fill (see BuildScoped), with the buffers they grew.
    private const int MaxKeptEdges = 1 << 14;
    private const int MaxKeptItems = 1 << 15;
    private const int MaxKeptPoints = 1 << 16;

    [ThreadStatic]
    private static ThreadSlot<Raster>? t_spare0;
    [ThreadStatic]
    private static ThreadSlot<Raster>? t_spare1;
    [ThreadStatic]
    private static ThreadSlot<FlatPath>? t_flat;

    private Edge[] _edges = new Edge[16];
    private int _count;
    private int[] _rowStart = [];
    private int[] _rowItems = [];
    private int[] _fill = [];
    private double _minX = double.MaxValue;
    private double _maxX = double.MinValue;
    private double _minY = double.MaxValue;
    private double _maxY = double.MinValue;
    private bool _rightClipped;
    // The tile rows this raster was built for: all of them, unless it is one band of a long stroke.
    private int _firstRow;
    private int _lastRow;
    private CancellationToken _cancel;
    private int _ticks;
    private bool _pooled;

    private Raster(int width, int height)
    {
        Width = width;
        Height = height;
        TilesX = (width + Tile.Size - 1) >> Tile.Shift;
        TilesY = (height + Tile.Size - 1) >> Tile.Shift;
        _lastRow = TilesY - 1;
    }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int TilesX { get; private set; }

    public int TilesY { get; private set; }

    public int MinTileX { get; private set; }

    public int MaxTileX { get; private set; } = -1;

    public int MinTileY { get; private set; }

    public int MaxTileY { get; private set; } = -1;

    /// <summary>Whether non-zero anti-aliased coverage comes from the union of the contours at pixel level (see <see cref="Path.UnionCoverage"/>).</summary>
    public bool UnionCoverage { get; private set; }

    /// <summary>Device x of the coordinate origin the edges are relative to; a whole number.</summary>
    public double OriginX { get; private set; }

    /// <summary>Device y of the coordinate origin the edges are relative to; a whole number.</summary>
    public double OriginY { get; private set; }

    public int EdgeCount => _count;

    public ReadOnlySpan<Edge> Edges => _edges.AsSpan(0, _count);

    /// <summary>The indices (into <see cref="Edges"/>) of the edges that touch tile row <paramref name="ty"/>.</summary>
    public ReadOnlySpan<int> RowEdges(int ty) => _rowItems.AsSpan(_rowStart[ty], _rowStart[ty + 1] - _rowStart[ty]);

    /// <summary>Whether tile (tx, ty) can change: false means nothing in the path touches it or reaches over it.</summary>
    public bool MayTouch(int tx, int ty) =>
        tx >= MinTileX && tx <= MaxTileX && ty >= MinTileY && ty <= MaxTileY && _rowStart[ty + 1] > _rowStart[ty];

    public static Raster Build(Path path, Matrix3x2 matrix, int width, int height, double tolerance, CancellationToken cancel = default)
    {
        var points = new FlatPath(Path.MaxFlattenedPoints) { Cancel = cancel };
        FlatPath flat = Flattener.FlattenRelative(path, matrix, tolerance, (0, 0, width, height), points);
        Raster r = Fill(new Raster(width, height) { _cancel = cancel }, flat);
        r.UnionCoverage = path.UnionCoverage;
        return r;
    }

    /// <summary>
    /// Like <see cref="Build"/>, for a raster that is used only by the calling operation and given back with <see cref="Recycle"/>: the
    /// flattened points, the edges and the buckets reuse the buffers of an earlier scoped raster on this thread, so a fill of a small
    /// shape allocates nothing. The result is identical to <see cref="Build"/>.
    /// </summary>
    /// <summary>
    /// An empty raster for tile rows <paramref name="firstRow"/> to <paramref name="lastRow"/> of an image, to be filled figure by figure
    /// with <see cref="Add"/> and closed with <see cref="Seal"/>. Only tiles of those rows may be asked of it.
    /// </summary>
    public static Raster Band(int width, int height, int firstRow, int lastRow, bool unionCoverage, int edgeEstimate, CancellationToken cancel)
    {
        // A band can hold millions of edges and the next one as many, so its buffers come from the pool.
        var r = new Raster(width, height) { _cancel = cancel, UnionCoverage = unionCoverage, _pooled = true };
        r._edges = Pools<Edge>.Pool.Rent(Math.Clamp(edgeEstimate, 16, MaxEdges));
        r._firstRow = firstRow;
        r._lastRow = lastRow;
        return r;
    }

    /// <summary>Adds flattened figures; all of them must be relative to the same origin.</summary>
    public void Add(FlatPath flat) => AddFigures(this, flat);

    /// <summary>Gives a band's buffers back to the pool. The raster must not be used afterwards.</summary>
    public void Release()
    {
        if (_pooled)
        {
            _pooled = false;
            Pools<Edge>.Pool.Return(_edges);
            ReturnInts(_rowStart);
            ReturnInts(_rowItems);
            ReturnInts(_fill);
            _edges = [];
            _rowStart = _rowItems = _fill = [];
            _count = 0;
        }
    }

    private static void ReturnInts(int[] a)
    {
        if (a.Length > 0)
        {
            Pools<int>.Pool.Return(a);
        }
    }

    private int[] Ints(int length) => _pooled ? Pools<int>.Pool.Rent(length) : new int[length];

    public void Seal()
    {
        Bucket();
        _cancel = default;
    }

    public static Raster BuildScoped(Path path, Matrix3x2 matrix, int width, int height, double tolerance, CancellationToken cancel = default)
    {
        ThreadSlot<FlatPath> kept = t_flat ??= CachedMemory.NewSlot<FlatPath>();
        FlatPath flat = kept.Value ?? new FlatPath(Path.MaxFlattenedPoints);
        kept.Value = null;
        flat.Reset();
        flat.Cancel = cancel;
        try
        {
            Flattener.FlattenRelative(path, matrix, tolerance, (0, 0, width, height), flat);
            Raster r;
            if (t_spare0 is { Value: { } a } first)
            {
                r = a;
                first.Value = null;
            }
            else if (t_spare1 is { Value: { } b } second)
            {
                r = b;
                second.Value = null;
            }
            else
            {
                r = new Raster(0, 0);
            }

            r.Reset(width, height);
            r._cancel = cancel;
            r = Fill(r, flat);
            r._cancel = default;
            r.UnionCoverage = path.UnionCoverage;
            return r;
        }
        finally
        {
            if (flat.Xy.Length <= MaxKeptPoints * 2)
            {
                kept.Value = flat;
            }
        }
    }

    /// <summary>Gives a raster made by <see cref="BuildScoped"/> back for reuse. The raster must not be used afterwards, by any thread.</summary>
    public void Recycle()
    {
        if (_edges.Length > MaxKeptEdges || _rowItems.Length > MaxKeptItems)
        {
            return;
        }

        ThreadSlot<Raster> first = t_spare0 ??= CachedMemory.NewSlot<Raster>();
        if (first.Value is null)
        {
            first.Value = this;
        }
        else
        {
            (t_spare1 ??= CachedMemory.NewSlot<Raster>()).Value ??= this;
        }
    }

    private void Reset(int width, int height)
    {
        Width = width;
        Height = height;
        TilesX = (width + Tile.Size - 1) >> Tile.Shift;
        TilesY = (height + Tile.Size - 1) >> Tile.Shift;
        _count = 0;
        _minX = double.MaxValue;
        _maxX = double.MinValue;
        _minY = double.MaxValue;
        _maxY = double.MinValue;
        _rightClipped = false;
        _firstRow = 0;
        _lastRow = TilesY - 1;
        UnionCoverage = false;
        MinTileX = 0;
        MaxTileX = -1;
        MinTileY = 0;
        MaxTileY = -1;
    }

    private static Raster Fill(Raster r, FlatPath flat)
    {
        AddFigures(r, flat);
        r.Bucket();
        return r;
    }

    private static void AddFigures(Raster r, FlatPath flat)
    {
        r.OriginX = flat.OriginX;
        r.OriginY = flat.OriginY;
        int begin = 0;
        for (int f = 0; f < flat.FigureCount; f++)
        {
            int end = flat.Ends[f];
            int n = end - begin;
            if (n >= 3)
            {
                // Every figure is filled as if closed.
                double px = flat.Xy[2 * (end - 1)], py = flat.Xy[(2 * (end - 1)) + 1];
                for (int i = begin; i < end; i++)
                {
                    double qx = flat.Xy[2 * i], qy = flat.Xy[(2 * i) + 1];
                    r.AddEdge(px, py, qx, qy);
                    px = qx;
                    py = qy;
                }
            }

            begin = end;
        }
    }

    private void AddEdge(double x0, double y0, double x1, double y1)
    {
        if (y0 == y1)
        {
            return;
        }

        double w = Width, h = Height;
        double dy0 = y0 + OriginY, dy1 = y1 + OriginY;
        double ylo = Math.Min(dy0, dy1), yhi = Math.Max(dy0, dy1);
        if (yhi <= 0 || ylo >= h)
        {
            return; // no pixel row of the image lies within the edge's vertical extent
        }

        double dx0 = x0 + OriginX, dx1 = x1 + OriginX;
        double xlo = Math.Min(dx0, dx1), xhi = Math.Max(dx0, dx1);
        if ((++_ticks & 0xFFF) == 0)
        {
            _cancel.ThrowIfCancellationRequested();
        }

        if (xlo >= w)
        {
            _rightClipped = true;
            return;
        }

        if (_count == MaxEdges)
        {
            throw new ImageLimitException($"The path produces more than {MaxEdges} edges inside the image.");
        }

        if (_count == _edges.Length)
        {
            if (_pooled)
            {
                Edge[] larger = Pools<Edge>.Pool.Rent(_edges.Length * 2);
                _edges.AsSpan(0, _count).CopyTo(larger);
                Pools<Edge>.Pool.Return(_edges);
                _edges = larger;
            }
            else
            {
                Array.Resize(ref _edges, _edges.Length * 2);
            }
        }

        if (xhi > w)
        {
            _rightClipped = true;
        }

        _edges[_count++] = new Edge { X0 = (float)x0, Y0 = (float)y0, X1 = (float)x1, Y1 = (float)y1 };
        _minX = Math.Min(_minX, Math.Clamp(xlo, 0, w));
        _maxX = Math.Max(_maxX, Math.Clamp(xhi, 0, w));
        _minY = Math.Min(_minY, Math.Clamp(ylo, 0, h));
        _maxY = Math.Max(_maxY, Math.Clamp(yhi, 0, h));
    }

    private void Bucket()
    {
        if (_rowStart.Length < TilesY + 1)
        {
            _rowStart = Ints(TilesY + 1);
            Array.Clear(_rowStart, 0, TilesY + 1);
        }
        else
        {
            Array.Clear(_rowStart, 0, TilesY + 1);
        }

        if (_count == 0)
        {
            return;
        }

        MinTileX = Math.Clamp((int)_minX >> Tile.Shift, 0, TilesX - 1);
        MaxTileX = _rightClipped ? TilesX - 1 : Math.Clamp(((int)Math.Ceiling(_maxX) - 1) >> Tile.Shift, MinTileX, TilesX - 1);
        MinTileY = Math.Clamp((int)_minY >> Tile.Shift, 0, TilesY - 1);
        MaxTileY = Math.Clamp(((int)Math.Ceiling(_maxY) - 1) >> Tile.Shift, MinTileY, TilesY - 1);
        MinTileY = Math.Max(MinTileY, _firstRow);
        MaxTileY = Math.Min(MaxTileY, _lastRow);

        long total = 0;
        for (int i = 0; i < _count; i++)
        {
            RowRange(in _edges[i], out int r0, out int r1);
            total += Math.Max(0, r1 - r0 + 1);
            for (int r = r0; r <= r1; r++)
            {
                _rowStart[r + 1]++;
            }
        }

        if (total > MaxBucketEntries)
        {
            throw new ImageLimitException("The path crosses too many tile rows (more than 2^25 edge-row pairs).");
        }

        for (int r = 0; r < TilesY; r++)
        {
            _rowStart[r + 1] += _rowStart[r];
        }

        if (_rowItems.Length < total)
        {
            _rowItems = Ints((int)total);
        }

        if (_fill.Length < TilesY)
        {
            _fill = Ints(TilesY);
            Array.Clear(_fill, 0, TilesY);
        }
        else
        {
            Array.Clear(_fill, 0, TilesY);
        }

        int[] fill = _fill;
        for (int i = 0; i < _count; i++)
        {
            RowRange(in _edges[i], out int r0, out int r1);
            for (int r = r0; r <= r1; r++)
            {
                _rowItems[_rowStart[r] + fill[r]++] = i;
            }
        }
    }

    private void RowRange(in Edge e, out int r0, out int r1)
    {
        double lo = Math.Clamp(Math.Min((double)e.Y0, e.Y1) + OriginY, 0, Height), hi = Math.Clamp(Math.Max((double)e.Y0, e.Y1) + OriginY, 0, Height);
        r0 = Math.Min((int)lo >> Tile.Shift, TilesY - 1);
        r1 = Math.Clamp(((int)Math.Ceiling(hi) - 1) >> Tile.Shift, r0, TilesY - 1);
        r0 = Math.Max(r0, _firstRow);
        r1 = Math.Min(r1, _lastRow);
    }
}
