using System.Numerics;
using OneImage.Drawing;
using Xunit;
using Path = OneImage.Drawing.Path;
using PathBuilder = OneImage.Drawing.PathBuilder;

namespace OneImage.Tests.Drawing;

/// <summary>Strokes whose half-width exceeds the radius of curvature: the stroke is the union of what the line sweeps.</summary>
public class StrokeWideTests
{
    private static readonly Rgba32 White = new(255, 255, 255, 255);

    private static byte[] Alpha(Path path, Pen pen, int w, int h, float opacity = 1f)
    {
        Rgba32[] px = Image.FromPixels<Rgba32>(new Rgba32[w * h], w, h).Draw(pen, path, opacity: opacity).ToArray<Rgba32>();
        return px.Select(p => p.A).ToArray();
    }

    private static Pen P(float width, StrokeJoin join = StrokeJoin.Miter, StrokeCap cap = StrokeCap.Butt) =>
        new(Brush.Solid(White), width, join, cap, 4f, null, 0f);

    private static Path Arc(float cx, float cy, float r, double a0, double a1)
    {
        // Cubic pieces of at most 90 degrees.
        int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(a1 - a0) / (Math.PI / 2)));
        double da = (a1 - a0) / n;
        double k = 4.0 / 3.0 * Math.Tan(da / 4);
        var b = new PathBuilder().MoveTo((float)(cx + (r * Math.Cos(a0))), (float)(cy + (r * Math.Sin(a0))));
        for (int i = 0; i < n; i++)
        {
            double s = a0 + (i * da), e = s + da;
            b.CubicBezierTo(
                (float)(cx + (r * (Math.Cos(s) - (k * Math.Sin(s))))), (float)(cy + (r * (Math.Sin(s) + (k * Math.Cos(s))))),
                (float)(cx + (r * (Math.Cos(e) + (k * Math.Sin(e))))), (float)(cy + (r * (Math.Sin(e) - (k * Math.Cos(e))))),
                (float)(cx + (r * Math.Cos(e))), (float)(cy + (r * Math.Sin(e))));
        }

        return b.Build();
    }

    [Fact]
    public void SemicircleStrokeWiderThanItsRadiusCoversTheSweptRegion()
    {
        // Radius 50, width 200, butt caps, the lower half circle around (150,150). The normals through the centre sweep: the lower
        // half plane out to 150 from the centre, and the upper half out to 50.
        byte[] a = Alpha(Arc(150, 150, 50, 0, Math.PI), P(200), 300, 400);
        Assert.Equal(255, a[(150 * 300) + 150]);
        Assert.Equal(255, a[(120 * 300) + 150]);
        Assert.Equal(255, a[(290 * 300) + 150]);
        Assert.Equal(255, a[(200 * 300) + 100]);
        Assert.Equal(0, a[(90 * 300) + 150]);
        Assert.Equal(0, a[(310 * 300) + 150]);
    }

    [Fact]
    public void FullCircleWiderThanItsDiameterIsAFilledDisc()
    {
        const int S = 400;
        float r = 40, w = 200;
        float outer = r + (w / 2);
        byte[] a = Alpha(Path.Circle(200, 200, r), P(w), S, S);
        double sum = 0;
        for (int y = 0; y < S; y++)
        {
            for (int x = 0; x < S; x++)
            {
                double d = Math.Sqrt(((x + 0.5 - 200) * (x + 0.5 - 200)) + ((y + 0.5 - 200) * (y + 0.5 - 200)));
                if (d < outer - 1.5)
                {
                    Assert.Equal(255, a[(y * S) + x]);
                }
                else if (d > outer + 1.5)
                {
                    Assert.Equal(0, a[(y * S) + x]);
                }

                sum += a[(y * S) + x] / 255.0;
            }
        }

        Assert.InRange(sum / (Math.PI * outer * outer), 0.995, 1.005);
    }

    [Fact]
    public void TranslucentWideStrokeIsEvenWhereTheSweptPartsOverlap()
    {
        byte[] a = Alpha(Path.Circle(200, 200, 40), P(200), 400, 400, opacity: 0.5f);
        foreach ((int x, int y) in new[] { (200, 200), (210, 190), (150, 200), (200, 300), (260, 260) })
        {
            Assert.InRange(a[(y * 400) + x], 126, 129);
        }
    }

    [Fact]
    public void StrokesNarrowerThanTheCurveIsRoundKeepTheSingleOutline()
    {
        // Half-width 20 on a radius-50 circle, a 0.5 px outline of a tiny circle, and a zigzag of short steps: none is a wide
        // curve, so none takes the sweep route (which is always flagged for the per-pixel union).
        Assert.False(Path.Circle(100, 100, 50).GenerateOutline(40f).UnionCoverage);
        Assert.False(Path.Circle(10, 10, 1.5f).GenerateOutline(0.5f, StrokeJoin.Round).UnionCoverage);
        Assert.True(Path.Circle(100, 100, 50).GenerateOutline(200f).UnionCoverage);
        var zig = new Vector2[200];
        for (int i = 0; i < zig.Length; i++)
        {
            zig[i] = new Vector2(10 + (i * 0.4f), 50 + ((i & 1) * 0.3f));
        }

        Assert.False(Path.Polyline(zig).GenerateOutline(5f, StrokeJoin.Round).UnionCoverage);
    }

    [Fact]
    public void ArcStrokesMatchTheDistanceFieldAtManyWidths()
    {
        foreach (float w in new[] { 30f, 99f, 101f, 140f, 200f, 320f })
        {
            AssertDistanceField(Arc(200, 200, 50, 0.3, 2.9), w);
            AssertDistanceField(Arc(200, 200, 50, 0, 2 * Math.PI), w);
        }
    }

    [Fact]
    public void TightCubicInsideAPathMatchesTheDistanceField()
    {
        Path p = new PathBuilder().MoveTo(40, 300).LineTo(120, 300)
            .CubicBezierTo(260, 300, 260, 330, 150, 330)
            .CubicBezierTo(100, 330, 330, 120, 340, 340)
            .LineTo(380, 380).Build();
        foreach (float w in new[] { 10f, 60f, 140f })
        {
            AssertDistanceField(p, w);
        }
    }

    [Fact]
    public void QuadraticCuspLikeTurnMatchesTheDistanceField()
    {
        Path p = new PathBuilder().MoveTo(100, 100).QuadraticBezierTo(300, 120, 110, 180).Build();
        foreach (float w in new[] { 20f, 120f, 240f })
        {
            AssertDistanceField(p, w);
        }
    }

    // With round joins and caps the stroke is every point within width/2 of the path. The path is sampled finely from its own
    // flattening by drawing a hairline-free reference: points are walked with the library's own flattener through GenerateOutline of
    // a zero-curvature proxy, so here the reference is built from the path's verbs directly.
    private static void AssertDistanceField(Path path, float w)
    {
        const int S = 400;
        List<Vector2> pts = Sample(path);
        byte[] a = Alpha(path, P(w, StrokeJoin.Round, StrokeCap.Round), S, S);
        float r = w / 2;
        int bad = 0;
        for (int y = 0; y < S; y++)
        {
            for (int x = 0; x < S; x++)
            {
                double best = double.MaxValue;
                var c = new Vector2(x + 0.5f, y + 0.5f);
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    best = Math.Min(best, DistToSegment(c, pts[i], pts[i + 1]));
                }

                if (best < r - 1.5 && a[(y * S) + x] != 255)
                {
                    bad++;
                }
                else if (best > r + 1.5 && a[(y * S) + x] != 0)
                {
                    bad++;
                }
            }
        }

        Assert.True(bad == 0, $"width {w}: {bad} pixels differ from the distance field");
    }

    private static double DistToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float l2 = ab.LengthSquared();
        float t = l2 == 0 ? 0 : Math.Clamp(Vector2.Dot(p - a, ab) / l2, 0, 1);
        return (p - (a + (ab * t))).Length();
    }

    private static List<Vector2> Sample(Path path)
    {
        // Flatten very finely through the library's own geometry: a hairline outline of the path is not needed, the stroke builder
        // is tested against points computed here from the commands.
        var list = new List<Vector2>();
        int c = 0;
        Vector2 cur = default;
        ReadOnlySpan<float> k = path.Coords;
        foreach (byte v in path.Verbs)
        {
            switch (v)
            {
                case 0:
                    cur = new Vector2(k[c], k[c + 1]);
                    c += 2;
                    list.Add(cur);
                    break;
                case 1:
                    cur = new Vector2(k[c], k[c + 1]);
                    c += 2;
                    list.Add(cur);
                    break;
                case 2:
                    {
                        var q1 = new Vector2(k[c], k[c + 1]);
                        var q2 = new Vector2(k[c + 2], k[c + 3]);
                        c += 4;
                        for (int i = 1; i <= 400; i++)
                        {
                            float t = i / 400f, u = 1 - t;
                            list.Add((u * u * cur) + (2 * u * t * q1) + (t * t * q2));
                        }

                        cur = q2;
                        break;
                    }

                case 3:
                    {
                        var c1 = new Vector2(k[c], k[c + 1]);
                        var c2 = new Vector2(k[c + 2], k[c + 3]);
                        var e = new Vector2(k[c + 4], k[c + 5]);
                        c += 6;
                        for (int i = 1; i <= 400; i++)
                        {
                            float t = i / 400f, u = 1 - t;
                            list.Add((u * u * u * cur) + (3 * u * u * t * c1) + (3 * u * t * t * c2) + (t * t * t * e));
                        }

                        cur = e;
                        break;
                    }
            }
        }

        return list;
    }
}
