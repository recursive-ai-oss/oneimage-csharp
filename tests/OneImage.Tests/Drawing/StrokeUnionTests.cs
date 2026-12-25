using System.Numerics;
using OneImage.Drawing;
using Xunit;
using Path = OneImage.Drawing.Path;
using PathBuilder = OneImage.Drawing.PathBuilder;

namespace OneImage.Tests.Drawing;

/// <summary>
/// A stroke that keeps doubling back in small steps has contours that lie on top of each other thousands of times. Merging them
/// into a union costs far more than the number of contours (a crossing for most pairs of neighbors, and many more rounds of
/// splitting), so past a size the outline is left unmerged and the rasterizer takes the union per sub-scanline.
/// </summary>
[Collection(MemoryMeasurement.Name)]
public class StrokeUnionTests
{
    private static readonly Rgba32 White = new(255, 255, 255, 255);

    // A nearly vertical line drawn as a staircase of tiny steps, as digitized plots are: every step turns back on itself.
    private static Path Staircase(int points, float step = 0.15f)
    {
        var pts = new Vector2[points];
        float x = 100f, y = 50f;
        for (int i = 0; i < points; i++)
        {
            pts[i] = new Vector2(x, y);
            if ((i & 1) == 0)
            {
                x += step;
            }
            else
            {
                x -= step;
            }

            y += (i % 9) == 8 ? 0.2f : 0.01f;
        }

        return Path.Polyline(pts);
    }

    private static byte[] Alpha(Path outline, int w, int h, float opacity = 1f) =>
        Image.FromPixels<Rgba32>(new Rgba32[w * h], w, h).Fill(White, outline, opacity: opacity).ToArray<Rgba32>().Select(p => p.A).ToArray();

    [Fact]
    public void LongDoubledBackStrokeIsNotMergedIntoAUnion()
    {
        Path line = Staircase(3000);
        Pen pen = new(Brush.Solid(White), 1.5f, StrokeJoin.Round);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Path outline = line.GenerateOutline(pen);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(outline.UnionCoverage);
        // Merging this outline into a union takes seconds and hundreds of megabytes; the outline itself is a few megabytes.
        Assert.True(allocated < 24 << 20, $"{allocated} bytes");
        Assert.True(outline.Verbs.Length < 100_000, $"{outline.Verbs.Length} verbs");
    }

    [Fact]
    public void ShortDoubledBackStrokeIsStillMerged()
    {
        Path outline = Path.Polyline([new(10, 50), new(80, 50), new(10, 52)]).GenerateOutline(new Pen(Brush.Solid(White), 8, StrokeJoin.Round));
        Assert.False(outline.UnionCoverage);
    }

    [Fact]
    public void AStrokeCrossingItselfVeryOftenIsNotMerged()
    {
        // A few hundred long segments that all cross each other: 8 KB of path, gigabytes as a geometric union.
        var tangle = new Vector2[600];
        for (int i = 0; i < tangle.Length; i++)
        {
            tangle[i] = new Vector2(i * 7919 % 1200, i * 104729 % 700);
        }

        // Back and forth along one line: nothing crosses, but every edge runs along every other.
        var line = new Vector2[500];
        for (int i = 0; i < line.Length; i++)
        {
            line[i] = new Vector2((i & 1) == 0 ? 10 + (i % 97) : 900 - (i % 89), 100);
        }

        foreach (Vector2[] points in new[] { tangle, line })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Path outline = Path.Polyline(points).GenerateOutline(new Pen(Brush.Solid(White), 1f));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(outline.UnionCoverage);
            Assert.True(allocated < 16 << 20, $"{allocated} bytes");
        }
    }

    [Fact]
    public void UnionCoverageFollowsTheOutline()
    {
        Path outline = Staircase(3000).GenerateOutline(new Pen(Brush.Solid(White), 1.5f, StrokeJoin.Round));
        Assert.True(outline.UnionCoverage);
        Assert.True(outline.Translate(3, 4).UnionCoverage);
        Assert.True(Path.Combine(Path.Circle(5, 5, 2), outline).UnionCoverage);
        Assert.False(Path.Combine(Path.Circle(5, 5, 2), Path.Circle(9, 9, 2)).UnionCoverage);
    }

    [Theory]
    [InlineData(1.5f, StrokeJoin.Round)]
    [InlineData(1.5f, StrokeJoin.Miter)]
    [InlineData(5f, StrokeJoin.Round)]
    public void PixelCoverageMatchesTheMergedUnion(float width, StrokeJoin join)
    {
        // The same stroke twice: merged exactly, and left unmerged so that the rasterizer takes the union. Sixteen sub-scanlines
        // quantize the height of near-horizontal edges to 1/16 of a pixel, so the two agree within a few levels of 255.
        Path line = Staircase(300, 0.4f);
        Path merged = StrokeBuilder.Build(line, width, join, StrokeCap.Butt, 4, default, 0, Path.DefaultTolerance, int.MaxValue, mergeCrossings: int.MaxValue);
        Path unmerged = StrokeBuilder.Build(line, width, join, StrokeCap.Butt, 4, default, 0, Path.DefaultTolerance, 0);
        Assert.False(merged.UnionCoverage);
        Assert.True(unmerged.UnionCoverage);

        byte[] a = Alpha(merged, 200, 120);
        byte[] b = Alpha(unmerged, 200, 120);
        int worst = 0, differing = 0;
        long inkA = 0, inkB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            worst = Math.Max(worst, d);
            differing += d > 0 ? 1 : 0;
            inkA += a[i];
            inkB += b[i];
        }

        Assert.True(inkA > 0);
        Assert.True(worst <= 20, $"worst {worst}, {differing} pixels differ");
        Assert.True(Math.Abs(inkA - inkB) < inkA / 200, $"ink {inkA} vs {inkB}");
    }

    [Fact]
    public void OverlapsArePaintedOnceWithoutTheMerge()
    {
        // Every pass over the same ground is in the outline; a half-transparent fill must still not come out darker than half.
        Path back = Path.Polyline([new(10, 50), new(190, 50), new(10, 50), new(190, 50), new(10, 51)]);
        Path outline = StrokeBuilder.Build(back, 6, StrokeJoin.Round, StrokeCap.Round, 4, default, 0, Path.DefaultTolerance, 0);
        Assert.True(outline.UnionCoverage);
        byte[] a = Alpha(outline, 200, 100, 0.5f);
        Assert.Equal(128, a.Max());
        Assert.Equal(128, a[(50 * 200) + 100]);
        Assert.Equal(0, a[(20 * 200) + 100]);
    }

    [Fact]
    public void TilesAndTheImageEdgeDoNotChangeTheUnionCoverage()
    {
        // The staircase runs across several 128-pixel tiles. Moved down by exactly one tile (and drawn into a taller image) it must
        // give the same rows; and the part left of, above and below the image must not leak into it.
        Path outline = StrokeBuilder.Build(Staircase(2000, 0.3f), 3, StrokeJoin.Round, StrokeCap.Butt, 4, default, 0, Path.DefaultTolerance, 0);
        Assert.True(outline.UnionCoverage);
        byte[] whole = Alpha(outline, 400, 300);
        byte[] moved = Alpha(outline.Translate(0, 128), 400, 428);
        Assert.True(whole.Max() == 255);
        int worst = 0;
        for (int y = 0; y < 300; y++)
        {
            for (int x = 0; x < 400; x++)
            {
                worst = Math.Max(worst, Math.Abs(whole[(y * 400) + x] - moved[((y + 128) * 400) + x]));
            }
        }

        Assert.True(worst <= 20, $"worst {worst}");
        byte[] cut = Alpha(outline.Translate(-98f, -80f), 400, 300);
        Assert.True(cut.Max() == 255);
        Assert.Equal(0, cut[(150 * 400) + 300]);
    }

    [Fact]
    public void BigStaircaseDrawsInBoundedMemory()
    {
        Path line = Staircase(12000);
        Path outline = line.GenerateOutline(new Pen(Brush.Solid(White), 3f, StrokeJoin.Round));
        long before = GC.GetTotalAllocatedBytes(precise: false);
        byte[] a = Alpha(outline, 300, 500);
        long allocated = GC.GetTotalAllocatedBytes(precise: false) - before;
        Assert.True(a.Max() == 255);
        Assert.True(allocated < 200 << 20, $"{allocated} bytes");
    }

    private static Path Ring(int points, float cx, float cy, float radius, float wobble)
    {
        var pts = new Vector2[points];
        for (int i = 0; i < points; i++)
        {
            double a = 2 * Math.PI * i / points;
            double r = radius + ((i & 1) == 0 ? wobble : -wobble);
            pts[i] = new Vector2((float)(cx + (r * Math.Cos(a))), (float)(cy + (r * Math.Sin(a))));
        }

        return Path.Polygon(pts);
    }

    [Theory]
    [InlineData(0, 1.5f, StrokeJoin.Round, StrokeCap.Butt)]
    [InlineData(0, 1.5f, StrokeJoin.Miter, StrokeCap.Square)]
    [InlineData(0, 6f, StrokeJoin.Round, StrokeCap.Round)]
    [InlineData(1, 2f, StrokeJoin.Round, StrokeCap.Butt)]
    [InlineData(1, 2f, StrokeJoin.Miter, StrokeCap.Butt)]
    [InlineData(2, 3f, StrokeJoin.Bevel, StrokeCap.Butt)]
    public void DrawingOnlyWhereTheImageIsMatchesTheWholeOutline(int shape, float width, StrokeJoin join, StrokeCap cap)
    {
        // Draw builds a long outline only near the image. Inside the image the pixels must equal those of the outline of the whole
        // path, for windows the path crosses, lies inside, lies beside, and for a transform.
        Path path = shape switch
        {
            0 => Staircase(4000, 0.3f),
            1 => Ring(3000, 120, 90, 80, 0.4f),
            _ => Ring(3000, 60, 40, 150, 3f),
        };
        var pen = new Pen(Brush.Solid(White), width, join, cap);
        foreach ((int w, int h, Matrix3x2? transform) in new (int, int, Matrix3x2?)[]
        {
            (240, 180, null),
            (90, 60, Matrix3x2.CreateTranslation(-95, -70)),
            (160, 120, Matrix3x2.CreateTranslation(-20, 300)),
            (200, 140, Matrix3x2.CreateRotation(0.4f) * Matrix3x2.CreateScale(0.9f)),
        })
        {
            Path outline = path.GenerateOutline(pen, PathStrokeExtensions.ToleranceFor(transform));
            byte[] whole = Image.FromPixels<Rgba32>(new Rgba32[w * h], w, h).Fill(White, outline, transform: transform).ToArray<Rgba32>().Select(p => p.A).ToArray();
            byte[] drawn = Image.FromPixels<Rgba32>(new Rgba32[w * h], w, h).Draw(pen, path, transform: transform).ToArray<Rgba32>().Select(p => p.A).ToArray();
            Assert.Equal(whole, drawn);
            using var canvas = new Canvas(w, h, PixelFormat.Rgba8);
            canvas.Draw(pen, path, transform: transform);
            Assert.Equal(whole, canvas.Snapshot().ToArray<Rgba32>().Select(p => p.A).ToArray());
        }
    }

    [Fact]
    public void AStrokeOfManySegmentsSeenThroughASmallImageCostsLittle()
    {
        Path line = Staircase(200_000, 0.3f);
        using var canvas = new Canvas(200, 200, PixelFormat.Rgba8);
        var pen = new Pen(Brush.Solid(White), 1.5f, StrokeJoin.Round);
        canvas.Draw(pen, line); // warm up
        long before = GC.GetTotalAllocatedBytes(precise: true);
        canvas.Draw(pen, line);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        // The path itself is 1.6 MB; building the outline of the whole path took about 500 bytes per segment.
        Assert.True(allocated < 40 << 20, $"{allocated} bytes");
    }
}
