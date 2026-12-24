using System.Numerics;
using OneImage.Drawing;
using Path = OneImage.Drawing.Path;

namespace OneImage;

public sealed partial class Canvas
{
    /// <summary>
    /// Strokes <paramref name="path"/> with <paramref name="pen"/>, in place. The geometry and rules are those of
    /// <see cref="Image.Draw(Pen, Path, bool, float, BlendMode, AlphaComposition, bool, Matrix3x2?, Path, IntersectionRule)"/>, and the pixels written are byte for byte what
    /// <c>Snapshot().Draw(...)</c> would show.
    /// </summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="path">The center line, in canvas pixel coordinates.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <param name="clip">Limits the drawing to the inside of this path (in image pixel coordinates, not moved by <paramref name="transform"/>): its coverage multiplies the stroke's, so only pixels inside both change, and edges blend smoothly. The default is no clip. With <paramref name="antialias"/> off the clip is sampled at pixel centers.</param>
    /// <param name="clipRule">Inside rule for the clip path. The default is <see cref="IntersectionRule.NonZero"/>.</param>
    /// <exception cref="ObjectDisposedException">The canvas was disposed.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> or <paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    /// <exception cref="ImageOperationException">The canvas is CMYK or Lab, or the composition would make a canvas without alpha transparent.</exception>
    /// <exception cref="ImageLimitException">The stroke is too complex.</exception>
    public void Draw(Pen pen, Path path, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null, Path? clip = null, IntersectionRule clipRule = IntersectionRule.NonZero)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(pen);
        ArgumentNullException.ThrowIfNull(path);
        FillSettings s = FillSettings.Check(antialias, IntersectionRule.NonZero, opacity, blend, composition, linear, transform, Format, clip, clipRule);
        // A long undashed stroke is already cut down to what the canvas shows; dashes are not, so they go in bands.
        if (pen.DashPattern.IsEmpty || !TryStrokeInBands(pen, path, s, PathStrokeExtensions.ToleranceFor(transform), default))
        {
            FillCore(pen.Brush, path.GenerateOutlineFor(pen, transform, Width, Height), s);
        }
    }

    /// <summary><see cref="Fill(Brush, Path, bool, IntersectionRule, float, BlendMode, AlphaComposition, bool, Matrix3x2?, Path?, IntersectionRule)"/> in normal mode, stopping when <paramref name="cancel"/> is signalled; a cancelled fill may have painted some tiles.</summary>
    internal void FillCancellable(Brush brush, Path path, bool antialias, IntersectionRule rule, float opacity, Matrix3x2? transform, Path? clip, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(brush);
        ArgumentNullException.ThrowIfNull(path);
        FillCore(brush, path, FillSettings.Check(antialias, rule, opacity, BlendMode.Normal, AlphaComposition.SrcOver, false, transform, Format, clip), cancel);
    }

    /// <summary>
    /// Strokes a long path without building its outline whole, stopping when <paramref name="cancel"/> is signalled. Paints the same
    /// pixels as filling the outline <c>GenerateOutline</c> gives
    /// with <paramref name="tolerance"/>. Returns false, having painted nothing, when the outline is small enough that the caller
    /// should build it (and may keep it).
    /// </summary>
    internal bool TryStrokeLong(Brush brush, Path path, float width, StrokeJoin join, StrokeCap cap, float miterLimit, ReadOnlySpan<float> dashPattern, float dashOffset, float tolerance, bool antialias, float opacity, Matrix3x2? transform, Path? clip, CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(path);
        var pen = new Pen(brush, width, join, cap, miterLimit, dashPattern, dashOffset);
        FillSettings s = FillSettings.Check(antialias, IntersectionRule.NonZero, opacity, BlendMode.Normal, AlphaComposition.SrcOver, false, transform, Format, clip);
        return TryStrokeInBands(pen, path, s, tolerance, cancel);
    }

    private bool TryStrokeInBands(Pen pen, Path path, FillSettings s, float strokeTolerance, CancellationToken cancel)
    {
        // Linear light on other than 8-bit storage runs through the image pipeline, which takes a whole raster.
        if (s.Linear && !FillPlan.CanBlendLinear8(Format))
        {
            return false;
        }

        StrokeRasters? stroke = StrokeRasters.TryPlan(path, pen.Width, pen.Join, pen.Cap, pen.MiterLimit, pen.DashPattern.Span, pen.DashOffset, strokeTolerance, s.Transform, Width, Height, s.Tolerance, cancel);
        if (stroke == null)
        {
            return false;
        }

        if (_srcOverArithmetic != SrcOverArithmetic.Rounded)
        {
            s = s with { Arithmetic = _srcOverArithmetic };
        }

        Raster? clip = s.Clip == null ? null : Raster.Build(s.Clip, Matrix3x2.Identity, Width, Height, s.Tolerance, cancel);
        for (int band = 0; band < stroke.BandCount; band++)
        {
            Raster raster = stroke.Build(band, cancel);
            FillRasterized(pen.Brush, path, s, raster, clip, cancel);
            raster.Release();
        }

        return true;
    }

    /// <summary>Strokes <paramref name="path"/> with a solid pen of one color and width; see <c>Draw(Pen, Path, ...)</c>. Joins are miter (limit 4), ends are butt.</summary>
    /// <param name="color">The color, straight alpha, in the canvas's color space.</param>
    /// <param name="width">Line width in pixels.</param>
    /// <param name="path">The center line.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <param name="clip">Limits the drawing to the inside of this path (in image pixel coordinates, not moved by <paramref name="transform"/>): its coverage multiplies the stroke's, so only pixels inside both change, and edges blend smoothly. The default is no clip. With <paramref name="antialias"/> off the clip is sampled at pixel centers.</param>
    /// <param name="clipRule">Inside rule for the clip path. The default is <see cref="IntersectionRule.NonZero"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void Draw(Rgba32 color, float width, Path path, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null, Path? clip = null, IntersectionRule clipRule = IntersectionRule.NonZero)
        => Draw(Pen.Solid(color, width), path, antialias, opacity, blend, composition, linear, transform, clip, clipRule);

    /// <summary>Draws a straight line from <paramref name="from"/> to <paramref name="to"/> with <paramref name="pen"/>; see <c>Draw</c> for every rule. Identical end points draw nothing.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="from">Start point.</param>
    /// <param name="to">End point.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void DrawLine(Pen pen, Vector2 from, Vector2 to, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, Path.Polyline([from, to]), antialias, opacity, blend, composition, linear, transform);

    /// <summary>Draws an open chain of straight lines through <paramref name="points"/>; see <c>Draw</c>.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="points">The vertices, at least two.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void DrawPolyline(Pen pen, ReadOnlySpan<Vector2> points, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, Path.Polyline(points), antialias, opacity, blend, composition, linear, transform);

    /// <summary>Draws the outline of a closed polygon through <paramref name="points"/>; see <c>Draw</c>.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="points">The vertices, at least three.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void DrawPolygon(Pen pen, ReadOnlySpan<Vector2> points, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, Path.Polygon(points), antialias, opacity, blend, composition, linear, transform);

    /// <summary>Draws a chain of cubic Bézier curves: the first point, then three points (two controls and an end) per curve; see <c>Draw</c>.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="points">1 + 3 × n points, n at least 1.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    /// <exception cref="ArgumentException"><paramref name="points"/> does not hold 1 + 3 × n points.</exception>
    public void DrawBeziers(Pen pen, ReadOnlySpan<Vector2> points, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, StrokeShapes.Beziers(points), antialias, opacity, blend, composition, linear, transform);

    /// <summary>Draws the outline of a rectangle; see <c>Draw</c>. The stroke is centered on the rectangle's edge.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="x">Left edge.</param>
    /// <param name="y">Top edge.</param>
    /// <param name="width">Width of the rectangle.</param>
    /// <param name="height">Height of the rectangle.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void DrawRectangle(Pen pen, float x, float y, float width, float height, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, Path.Rectangle(x, y, width, height), antialias, opacity, blend, composition, linear, transform);

    /// <summary>Draws the outline of an ellipse; see <c>Draw</c>. The stroke is centered on the ellipse's edge.</summary>
    /// <param name="pen">Width, join, cap, dashes and brush.</param>
    /// <param name="cx">Center x.</param>
    /// <param name="cy">Center y.</param>
    /// <param name="rx">Horizontal radius.</param>
    /// <param name="ry">Vertical radius.</param>
    /// <param name="antialias">Smooth edges. The default is <see langword="true"/>.</param>
    /// <param name="opacity">Multiplier for the brush alpha, 0 to 1. The default is 1.</param>
    /// <param name="blend">Blend mode. The default is <see cref="BlendMode.Normal"/>.</param>
    /// <param name="composition">Porter-Duff operator. The default is <see cref="AlphaComposition.SrcOver"/>.</param>
    /// <param name="linear">Blend in linear light. The default is <see langword="false"/>.</param>
    /// <param name="transform">Applied to the stroke outline (so it scales the width too). The default is none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pen"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An argument is out of range.</exception>
    public void DrawEllipse(Pen pen, float cx, float cy, float rx, float ry, bool antialias = true, float opacity = 1f, BlendMode blend = BlendMode.Normal, AlphaComposition composition = AlphaComposition.SrcOver, bool linear = false, Matrix3x2? transform = null)
        => Draw(pen, Path.Ellipse(cx, cy, rx, ry), antialias, opacity, blend, composition, linear, transform);
}
