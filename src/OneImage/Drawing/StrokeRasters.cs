using System.Numerics;

namespace OneImage.Drawing;

/// <summary>Receives the contours of a stroke as they are built (see <see cref="StrokeBuilder.Walk"/>).</summary>
internal interface IStrokeSink
{
    /// <summary>Whether a dash along these points, whose stroke reaches at most <paramref name="reach"/> from them, need not be built.</summary>
    bool Skips(double[] xy, int count, double reach, int verbs, bool overlaps);

    /// <summary>One closed contour of the outline.</summary>
    void Contour(ReadOnlySpan<byte> verbs, ReadOnlySpan<float> coords);
}

/// <summary>
/// A long stroke rasterized a few tile rows at a time. The outline is never held whole: a first walk over it finds what a whole
/// build would have decided (union or exact-area coverage, the corner the edges are relative to, the limits) and how many edges
/// each tile row gets; then each band of rows walks it again and keeps only its own edges. The edges are those of the whole
/// outline, in the same order, so the pixels are the same. Contours that cannot change a pixel of the image or the band are
/// left out, and dashes among them are not even built.
/// </summary>
internal sealed class StrokeRasters
{
    /// <summary>Outlines of more verbs than this are rasterized in bands. Settable so tests can band small strokes.</summary>
    internal static int StreamVerbs { get; set; } = 1 << 16;

    /// <summary>About how many edges one band holds (a single tile row may hold more). Settable for tests.</summary>
    internal static int BandEdges { get; set; } = 1 << 19;

    private readonly FlatPath _flat;
    private readonly float _width, _miterLimit, _dashOffset;
    private readonly StrokeJoin _join;
    private readonly StrokeCap _cap;
    private readonly float[] _dash;
    private readonly double _strokeTolerance;
    private readonly Matrix3x2 _matrix;
    private readonly int _imageWidth, _imageHeight;
    private readonly double _rasterTolerance;
    private bool _union;
    private double _cornerX, _cornerY;
    private int[] _bandStarts = [];
    private int[] _bandEdges = [];

    private StrokeRasters(FlatPath flat, float width, StrokeJoin join, StrokeCap cap, float miterLimit, float[] dash, float dashOffset, double strokeTolerance, Matrix3x2 matrix, int imageWidth, int imageHeight, double rasterTolerance)
    {
        _flat = flat;
        _width = width;
        _join = join;
        _cap = cap;
        _miterLimit = miterLimit;
        _dash = dash;
        _dashOffset = dashOffset;
        _strokeTolerance = strokeTolerance;
        _matrix = matrix;
        _imageWidth = imageWidth;
        _imageHeight = imageHeight;
        _rasterTolerance = rasterTolerance;
    }

    public int BandCount => _bandStarts.Length - 1;

    /// <summary>The band holding tile row <paramref name="ty"/>.</summary>
    public int BandOf(int ty)
    {
        int i = Array.BinarySearch(_bandStarts, ty);
        return i >= 0 ? Math.Min(i, BandCount - 1) : ~i - 1;
    }

    /// <summary>
    /// Plans a stroke, or returns null when its outline is small enough to build whole (the caller then does that). Throws what
    /// building the outline would throw.
    /// </summary>
    public static StrokeRasters? TryPlan(Path path, float width, StrokeJoin join, StrokeCap cap, float miterLimit, ReadOnlySpan<float> dash, float dashOffset, double strokeTolerance, Matrix3x2 matrix, int imageWidth, int imageHeight, double rasterTolerance, CancellationToken cancel)
    {
        // A cheap look at the path first, so that ordinary strokes are not walked twice.
        if (!(width > 0) || path.IsEmpty || PathWork.Estimate(path, Matrix3x2.Identity, 0, width, dash) < StreamVerbs / 16
            || !float.IsFinite(matrix.M31) || !float.IsFinite(matrix.M32))
        {
            return null;
        }

        var points = new FlatPath(Path.MaxFlattenedPoints) { Cancel = cancel };
        FlatPath flat = Flattener.Flatten(path, Matrix3x2.Identity, strokeTolerance, null, points);
        var r = new StrokeRasters(flat, width, join, cap, miterLimit, dash.ToArray(), dashOffset, strokeTolerance, matrix, imageWidth, imageHeight, rasterTolerance);
        return r.Survey(cancel) ? r : null;
    }

    private bool Survey(CancellationToken cancel)
    {
        var survey = new Sink(this, 0, _imageHeight) { Rows = new int[((_imageHeight + Tile.Size - 1) >> Tile.Shift) + 1] };
        (bool found, int verbs) = StrokeBuilder.Walk(_flat, _width, _join, _cap, _miterLimit, _dash, _dashOffset, _strokeTolerance, survey, cancel);
        _union = found;
        if (verbs <= StreamVerbs || (_union && verbs <= StrokeBuilder.MaxMergeVerbs)
            || survey.MaxX - survey.MinX > 1e38 || survey.MaxY - survey.MinY > 1e38)
        {
            return false;
        }

        _cornerX = survey.MinX == double.MaxValue ? 0 : Math.Floor(survey.MinX);
        _cornerY = survey.MinY == double.MaxValue ? 0 : Math.Floor(survey.MinY);

        // Consecutive tile rows share a band while their edges fit; very long strokes get at most a few dozen bands, as each walks the path.
        long sum = 0, running = 0, total2 = 0;
        int rows = survey.Rows.Length - 1;
        for (int ty = 0; ty < rows; ty++)
        {
            running += survey.Rows[ty];
            total2 += running;
        }

        long budget = Math.Max(BandEdges, total2 / 32);
        var starts = new List<int> { 0 };
        var sizes = new List<int>();
        running = 0;
        for (int ty = 0; ty < rows; ty++)
        {
            running += survey.Rows[ty];
            if (ty > starts[^1] && sum + running > budget)
            {
                starts.Add(ty);
                sizes.Add((int)Math.Min(sum, int.MaxValue / 2));
                sum = 0;
            }

            sum += running;
        }

        starts.Add(rows);
        sizes.Add((int)Math.Min(sum, int.MaxValue / 2));
        _bandEdges = [.. sizes];
        _bandStarts = [.. starts];
        return true;
    }

    /// <summary>Builds the edges of one band. Safe to call from any thread.</summary>
    public Raster Build(int band, CancellationToken cancel)
    {
        int first = _bandStarts[band], last = _bandStarts[band + 1] - 1;
        Raster raster = Raster.Band(_imageWidth, _imageHeight, first, last, _union, _bandEdges[band], cancel);
        var sink = new Sink(this, first << Tile.Shift, Math.Min(_imageHeight, (last + 1) << Tile.Shift))
        {
            Raster = raster,
            Flat = new FlatPath(Path.MaxFlattenedPoints),
            Cancel = cancel,
        };
        StrokeBuilder.Walk(_flat, _width, _join, _cap, _miterLimit, _dash, _dashOffset, _strokeTolerance, sink, cancel);
        raster.Seal();
        return raster;
    }

    // The first walk (Rows set) measures; the walks of the bands (Raster set) keep edges.
    private sealed class Sink(StrokeRasters owner, int top, int bottom) : IStrokeSink
    {
        private readonly double _m11 = owner._matrix.M11, _m12 = owner._matrix.M12, _m21 = owner._matrix.M21, _m22 = owner._matrix.M22;
        private readonly double _ipx = Math.Floor((double)owner._matrix.M31), _ipy = Math.Floor((double)owner._matrix.M32);
        private readonly double _fx = owner._matrix.M31 - Math.Floor((double)owner._matrix.M31), _fy = owner._matrix.M32 - Math.Floor((double)owner._matrix.M32);

        public double MinX = double.MaxValue, MinY = double.MaxValue, MaxX = double.MinValue, MaxY = double.MinValue;

        /// <summary>Differences of the number of edges from one tile row to the next.</summary>
        public int[]? Rows;

        public Raster? Raster;
        public FlatPath? Flat;
        public CancellationToken Cancel;

        // A closed contour wholly above, below or right of the rows wanted has no edge in them. One wholly left of the image
        // does not either: it goes round and comes back, so it adds nothing to the winding of the pixels to its right.
        private bool Far(double minX, double minY, double maxX, double maxY) =>
            maxY + _ipy < top - 1 || minY + _ipy > bottom + 1 || minX + _ipx > owner._imageWidth + 1 || maxX + _ipx < -1;

        public bool Skips(double[] xy, int count, double reach, int verbs, bool overlaps)
        {
            double x0 = xy[0], y0 = xy[1], x1 = x0, y1 = y0;
            for (int i = 1; i < count; i++)
            {
                x0 = Math.Min(x0, xy[2 * i]);
                x1 = Math.Max(x1, xy[2 * i]);
                y0 = Math.Min(y0, xy[(2 * i) + 1]);
                y1 = Math.Max(y1, xy[(2 * i) + 1]);
            }

            x0 -= reach;
            y0 -= reach;
            x1 += reach;
            y1 += reach;
            double minX = Math.Min(x0 * _m11, x1 * _m11) + Math.Min(y0 * _m21, y1 * _m21) + _fx;
            double minY = Math.Min(x0 * _m12, x1 * _m12) + Math.Min(y0 * _m22, y1 * _m22) + _fy;
            double maxX = Math.Max(x0 * _m11, x1 * _m11) + Math.Max(y0 * _m21, y1 * _m21) + _fx;
            double maxY = Math.Max(x0 * _m12, x1 * _m12) + Math.Max(y0 * _m22, y1 * _m22) + _fy;
            if (!(Math.Abs(minX) < 1e30 && Math.Abs(minY) < 1e30 && Math.Abs(maxX) < 1e30 && Math.Abs(maxY) < 1e30) || !Far(minX, minY, maxX, maxY))
            {
                return false;
            }

            // While measuring, a dash is left out only if it cannot change anything the whole outline would decide: the choice
            // between merging and union coverage, and the corner the edges are relative to.
            return Rows == null || (verbs > StrokeBuilder.MaxMergeVerbs && (overlaps || count <= 2) && minX >= MinX && minY >= MinY);
        }

        public void Contour(ReadOnlySpan<byte> verbs, ReadOnlySpan<float> coords)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            int previous = -1;
            for (int i = 0; i + 1 < coords.Length; i += 2)
            {
                double x = ((double)coords[i] * _m11) + ((double)coords[i + 1] * _m21) + _fx;
                double y = ((double)coords[i] * _m12) + ((double)coords[i + 1] * _m22) + _fy;
                if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 3e38 || Math.Abs(y) > 3e38)
                {
                    throw new ImageOperationException("The transform moves a path coordinate out of the finite range.");
                }

                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                if (Rows != null)
                {
                    int row = (int)Math.Clamp((y + _ipy) / Tile.Size, 0, Rows.Length - 2);
                    if (previous >= 0)
                    {
                        Rows[Math.Min(previous, row)]++;
                        Rows[Math.Max(previous, row) + 1]--;
                    }

                    previous = row;
                }
            }

            MinX = Math.Min(MinX, minX);
            MinY = Math.Min(MinY, minY);
            MaxX = Math.Max(MaxX, maxX);
            MaxY = Math.Max(MaxY, maxY);
            if (Raster == null || Far(minX, minY, maxX, maxY))
            {
                return;
            }

            Flat!.Reset();
            Flat.Cancel = Cancel;
            Flattener.FlattenAt(verbs, coords, owner._matrix, owner._cornerX, owner._cornerY, owner._rasterTolerance, (0, 0, owner._imageWidth, owner._imageHeight), Flat);
            Raster.Add(Flat);
        }
    }
}
