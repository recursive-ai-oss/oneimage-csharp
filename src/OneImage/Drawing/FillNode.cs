using System.Globalization;
using System.Numerics;

namespace OneImage.Drawing;

/// <summary>Names a fill as another op (a stroke) in descriptors: the op name, the path to show, and extra parameters.</summary>
internal sealed record FillLabel(string Name, Path Path, OpParameter[] Extra);

/// <summary>
/// A path, its transform and the image size it will be rasterized for; builds the raster once, on first use, for any number of
/// threads. A long stroke is built a band of tile rows at a time instead (see <see cref="StrokeRasters"/>), and the last two
/// bands are kept. A build that is cancelled leaves nothing behind.
/// </summary>
internal sealed class RasterSource
{
    private readonly Path? _path;
    private readonly Matrix3x2 _transform;
    private readonly int _width, _height;
    private readonly double _tolerance;
    private readonly StrokeRasters? _stroke;
    private readonly object _gate = new();
    private Raster? _raster;
    private (int Index, Raster Raster)? _band0, _band1;

    public RasterSource(Path path, Matrix3x2 transform, int width, int height, double tolerance)
    {
        _path = path;
        _transform = transform;
        _width = width;
        _height = height;
        _tolerance = tolerance;
    }

    public RasterSource(StrokeRasters stroke) => _stroke = stroke;

    /// <summary>The raster to ask about the tiles of row <paramref name="ty"/>.</summary>
    public Raster For(int ty, CancellationToken cancel)
    {
        if (_stroke == null && Volatile.Read(ref _raster) is { } built)
        {
            return built;
        }

        lock (_gate)
        {
            if (_stroke == null)
            {
                return _raster ??= Raster.Build(_path!, _transform, _width, _height, _tolerance, cancel);
            }

            int index = _stroke.BandOf(ty);
            if (_band0 is { } a && a.Index == index)
            {
                return a.Raster;
            }

            if (_band1 is { } b && b.Index == index)
            {
                return b.Raster;
            }

            Raster raster = _stroke.Build(index, cancel);
            _band1 = _band0;
            _band0 = (index, raster);
            return raster;
        }
    }
}

/// <summary>
/// Fills a path with a brush over its input. An output tile that the path cannot touch is the input's own tile; a tile it can
/// touch is rasterized first, and only if some pixel has coverage is the input copied and painted.
/// </summary>
internal sealed class FillNode : Node
{
    private readonly RasterSource _source;
    private readonly RasterSource? _clip;
    private readonly FillPlan _plan;

    public FillNode(Node input, RasterSource source, FillPlan plan, OpDescriptor descriptor, RasterSource? clip = null)
        : base(input.Width, input.Height, input.Format, descriptor, [input, .. plan.Brush.Sources])
    {
        _source = source;
        _plan = plan;
        _clip = clip;
    }

    protected override Tile ComputeTile(int tx, int ty, RenderContext context)
    {
        // A run of fills on top of each other (a drawing built shape by shape) is computed from the tile under the whole run:
        // painting the layers in order on one copy gives the same bytes as a node per layer would, without a tile per layer.
        RasterScratch scratch = RasterScratch.Rent();
        List<FillNode> layers = scratch.Layers;
        layers.Clear();
        Node source = this;
        while (source is FillNode f)
        {
            layers.Add(f);
            source = f.Inputs[0];
        }

        layers.Reverse();
        Tile back;
        try
        {
            back = source.GetTile(tx, ty, context);
        }
        catch
        {
            layers.Clear();
            RasterScratch.Return(scratch);
            throw;
        }

        Tile? result = null;
        scratch.Cancel = context.CancellationToken;
        try
        {
            ImageRect rect = TileRect(tx, ty);
            foreach (FillNode layer in layers)
            {
                Raster raster = layer._source.For(ty, context.CancellationToken);
                Raster? clip = layer._clip?.For(ty, context.CancellationToken);
                if (!raster.MayTouch(tx, ty) || (clip != null && !clip.MayTouch(tx, ty)))
                {
                    continue;
                }

                FillSettings st = layer._plan.Settings;
                if (!TileRasterizer.Rasterize(raster, tx, ty, rect.Width, rect.Height, scratch, st.Antialias, st.Rule))
                {
                    continue;
                }

                if (clip != null && !TileRasterizer.ApplyClip(clip, tx, ty, rect.Width, rect.Height, scratch, st.Antialias, st.ClipRule))
                {
                    continue;
                }

                if (result == null)
                {
                    result = Tile.Rent(back.Length, clear: false);
                    back.Span.CopyTo(result.Span);
                }

                layer._plan.Paint(result.Span, rect.Width, rect.Height, rect.X, rect.Y, scratch);
            }

            if (result == null)
            {
                return back;
            }

            Tile done = result;
            result = null;
            back.Release();
            return done;
        }
        catch
        {
            result?.Release();
            back.Release();
            throw;
        }
        finally
        {
            layers.Clear();
            RasterScratch.Return(scratch);
        }
    }

    /// <summary>Describes a fill for an op descriptor.</summary>
    public static OpDescriptor Describe(string name, Brush brush, Path path, FillSettings s, FillLabel? label = null)
    {
        if (label != null)
        {
            name = label.Name + name.AsSpan(4).ToString();
            return new OpDescriptor(name, () => Parameters(brush, label.Path, s, label.Extra));
        }

        return new OpDescriptor(name, () => Parameters(brush, path, s, null));
    }

    private static OpParameter[] Parameters(Brush brush, Path path, FillSettings s, OpParameter[]? extra)
    {
        var p = new List<OpParameter>(brush.Describe())
        {
            new("rule", s.Rule == IntersectionRule.NonZero ? "nonzero" : "evenodd"),
            new("antialias", s.Antialias),
            new("opacity", (double)s.Opacity),
            new("mode", BlendNames.Name(s.Blend) ?? "normal"),
            new("alpha", BlendNames.Name(s.Composition)),
            new("linear", s.Linear),
            new("m11", (double)s.Transform.M11),
            new("m12", (double)s.Transform.M12),
            new("m21", (double)s.Transform.M21),
            new("m22", (double)s.Transform.M22),
            new("m31", (double)s.Transform.M31),
            new("m32", (double)s.Transform.M32),
            new("path", DescribePath(path)),
        };
        if (s.Arithmetic != SrcOverArithmetic.Rounded)
        {
            p.Add(new OpParameter("arithmetic", SrcOverArithmeticNames.Name(s.Arithmetic)));
        }

        if (s.Clip != null)
        {
            p.Add(new OpParameter("clip", DescribePath(s.Clip)));
            p.Add(new OpParameter("clip-rule", s.ClipRule == IntersectionRule.NonZero ? "nonzero" : "evenodd"));
        }

        if (extra != null)
        {
            p.AddRange(extra);
        }

        return [.. p];
    }

    // Small paths are described in full as SVG path data; a big one by its size and a 64-bit FNV-1a hash of its numbers,
    // so building a fill never costs a string as big as the path.
    internal static string DescribePath(Path path)
    {
        if (path.Verbs.Length <= 1024)
        {
            return path.ToSvg();
        }

        ulong h = 14695981039346656037UL;
        foreach (byte v in path.Verbs)
        {
            h = (h ^ v) * 1099511628211UL;
        }

        foreach (float f in path.Coords)
        {
            h = (h ^ BitConverter.SingleToUInt32Bits(f)) * 1099511628211UL;
        }

        return string.Create(CultureInfo.InvariantCulture, $"hash:{path.Verbs.Length}:{h:x16}");
    }
}

/// <summary>
/// Takes tiles the path can touch from <c>processed</c> (the fill, run in another space) and every other tile from the
/// untouched base, so pixels the fill cannot reach are never converted back and forth.
/// </summary>
internal sealed class FillSelectNode : Node
{
    private readonly RasterSource _source;

    public FillSelectNode(Node original, Node processed, RasterSource source, OpDescriptor descriptor)
        : base(original.Width, original.Height, original.Format, descriptor, original, processed) => _source = source;

    protected override Tile ComputeTile(int tx, int ty, RenderContext context) =>
        Inputs[_source.For(ty, context.CancellationToken).MayTouch(tx, ty) ? 1 : 0].GetTile(tx, ty, context);
}
