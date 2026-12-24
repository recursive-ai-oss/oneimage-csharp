using System.Numerics;
using OneImage.Drawing;
using Xunit;
using Path = OneImage.Drawing.Path;

namespace OneImage.Tests.Drawing;

/// <summary>A long stroke is rasterized a band of rows at a time, without its outline; it paints what the whole outline paints.</summary>
[Collection(MemoryMeasurement.Name)]
public sealed class StrokeBandTests : IDisposable
{
    private readonly int _streamVerbs = StrokeRasters.StreamVerbs;
    private readonly int _bandEdges = StrokeRasters.BandEdges;

    public void Dispose()
    {
        StrokeRasters.StreamVerbs = _streamVerbs;
        StrokeRasters.BandEdges = _bandEdges;
    }

    // A wandering line that leaves the image on every side, doubles back on itself and has curves.
    private static Path Wander(int segments, int seed)
    {
        var random = new Random(seed);
        var b = new PathBuilder().MoveTo(10.3f, 12.7f);
        float x = 10.3f, y = 12.7f;
        for (int i = 0; i < segments; i++)
        {
            x = Math.Clamp(x + (random.Next(-900, 901) / 10f), -150, 450);
            y = Math.Clamp(y + (random.Next(-900, 901) / 10f), -150, 550);
            if (i % 17 == 0)
            {
                b.QuadraticBezierTo(x + 20, y - 30, x, y);
            }
            else
            {
                b.LineTo(x, y);
            }

            if (i % 101 == 100)
            {
                b.MoveTo(x + 5, y + 5);
            }
        }

        return b.Build();
    }

    private static Pen[] Pens() =>
    [
        Pen.Solid(new Rgba32(20, 40, 60, 200), 1f),
        Pen.Solid(new Rgba32(20, 40, 60, 200), 7.5f),
        new Pen(Brush.Solid(new Rgba32(200, 10, 10, 160)), 3f, StrokeJoin.Round, StrokeCap.Round, dashPattern: [4f, 3f]),
        new Pen(Brush.Solid(new Rgba32(0, 0, 0, 255)), 1f, dashPattern: [1f]),
        new Pen(Brush.Solid(new Rgba32(0, 90, 0, 255)), 5f, StrokeJoin.Miter, StrokeCap.Square, dashPattern: [0f, 9f, 30f, 2f], dashOffset: 3f),
    ];

    private static readonly Matrix3x2?[] Transforms =
        [null, Matrix3x2.CreateRotation(0.4f) * Matrix3x2.CreateTranslation(130.25f, -40.5f), Matrix3x2.CreateScale(2.5f, 0.6f) * Matrix3x2.CreateTranslation(-300, 7)];

    private enum How
    {
        Canvas,
        Image,
        Long,
    }

    private static Rgba32[] Draw(Pen pen, Path path, Matrix3x2? transform, bool antialias, How how)
    {
        using var canvas = new Canvas(300, 400, PixelFormat.Rgba8);
        var pixels = new Rgba32[300 * 400];
        if (how == How.Image)
        {
            canvas.Snapshot().Draw(pen, path, antialias, transform: transform).CopyPixelsTo<Rgba32>(pixels, new ImageRect(0, 0, 300, 400));
            return pixels;
        }

        if (how == How.Canvas)
        {
            canvas.Draw(pen, path, antialias, transform: transform);
        }
        else
        {
            // The entry for callers that would otherwise build the outline and fill it.
            float tolerance = PathStrokeExtensions.ToleranceFor(transform);
            if (!canvas.TryStrokeLong(pen.Brush, path, pen.Width, pen.Join, pen.Cap, pen.MiterLimit, pen.DashPattern.Span, pen.DashOffset, tolerance, antialias, 1f, transform, null, default))
            {
                canvas.Fill(pen.Brush, path.GenerateOutline(pen, tolerance), antialias, transform: transform);
            }
        }

        canvas.CopyTo<Rgba32>(pixels, new ImageRect(0, 0, 300, 400));
        return pixels;
    }

    [Theory]
    [InlineData(40, true, 0)]
    [InlineData(700, true, 0)]
    [InlineData(700, false, 0)]
    [InlineData(700, true, 1)]
    [InlineData(40, true, 2)]
    [InlineData(700, true, 2)]
    [InlineData(700, false, 2)]
    public void BandsPaintWhatTheWholeOutlinePaints(int segments, bool antialias, int how)
    {
        Path path = Wander(segments, segments);
        foreach (Pen pen in Pens())
        {
            foreach (Matrix3x2? transform in Transforms)
            {
                StrokeRasters.StreamVerbs = int.MaxValue;
                Rgba32[] whole = Draw(pen, path, transform, antialias, (How)how);
                StrokeRasters.StreamVerbs = 0;
                StrokeRasters.BandEdges = 16;
                Assert.Equal(whole, Draw(pen, path, transform, antialias, (How)how));
            }
        }
    }

    [Fact]
    public void ALongDashedStrokeIsBanded()
    {
        Path path = Wander(3000, 5);
        StrokeRasters? stroke = StrokeRasters.TryPlan(path, 1f, StrokeJoin.Miter, StrokeCap.Butt, 4f, [1f], 0f, 0.1, Matrix3x2.Identity, 300, 400, 0.1, default);
        Assert.NotNull(stroke);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACancelledStrokeOrFillStops(bool dashed)
    {
        Path path = Wander(3000, 5);
        using var canvas = new Canvas(300, 400, PixelFormat.Rgba8);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        float[] dash = dashed ? [1f] : [];
        Assert.ThrowsAny<OperationCanceledException>(() => canvas.TryStrokeLong(Brush.Solid(new Rgba32(0, 0, 0, 255)), path, 1f, StrokeJoin.Miter, StrokeCap.Butt, 4f, dash, 0f, 0.1f, true, 1f, null, null, cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => canvas.FillCancellable(Brush.Solid(new Rgba32(0, 0, 0, 255)), path, true, IntersectionRule.NonZero, 1f, null, null, cancel.Token));
    }

    [Fact]
    public void ALazyStrokeSurvivesACancelledRead()
    {
        Path path = Wander(3000, 5);
        using var canvas = new Canvas(300, 400, PixelFormat.Rgba8);
        Image image = canvas.Snapshot().Draw(Pen.Solid(new Rgba32(0, 0, 0, 255), 1f), path);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => image.ToArray<Rgba32>(cancellationToken: cancel.Token));
        Assert.Contains(image.ToArray<Rgba32>(), p => p.A != 0);
    }
}
