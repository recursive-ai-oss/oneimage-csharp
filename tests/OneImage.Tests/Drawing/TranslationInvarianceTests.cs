using System.Numerics;
using OneImage.Drawing;
using Xunit;
using IntersectionRule = OneImage.Drawing.IntersectionRule;
using Path = OneImage.Drawing.Path;

namespace OneImage.Tests.Drawing;

/// <summary>
/// A shape drawn at positions that differ by whole pixels must give identical pixels, whichever tiles and columns it lands on.
/// Each case draws the same content twice, on canvases big enough for both positions, and compares the two painted regions.
/// </summary>
public class TranslationInvarianceTests
{
    private const int RegionW = 300, RegionH = 260;

    // Positions of the shape's origin inside the canvas. A and B differ by a whole number of pixels in x and/or y.
    public static TheoryData<int, int, int, int> Moves()
    {
        var d = new TheoryData<int, int, int, int>();
        foreach (int s in new[] { 1, 11, 16, 100, 111, 256, 300, 1000, 4097 })
        {
            d.Add(20, 20, 20 + s, 20);
            d.Add(20, 20, 20 + s, 20 + (s % 700));
            if (s <= 1000)
            {
                d.Add(20, 20, 20, 20 + s);
            }
        }

        // Negative shifts: the second position is left of / above the first.
        d.Add(2000, 1000, 2000 - 11, 1000 - 111);
        d.Add(4200, 20, 100, 20);
        d.Add(300, 1100, 300, 20);
        d.Add(127, 127, 128, 128);
        d.Add(128, 128, 127, 127);
        return d;
    }

    private static Matrix3x2 Placement(int x, int y) =>
        // Fractional scale and rotation (not exactly representable), and a translation whose fraction is exact in a float.
        Matrix3x2.CreateRotation(0.2113f) * Matrix3x2.CreateScale(1.37f, 0.93f) * Matrix3x2.CreateTranslation(x + 0.375f, y + 0.640625f);

    // A glyph-like outline: curves, a counter wound the other way, a thin spur and a sharp corner.
    private static Path Curvy()
    {
        var b = new PathBuilder();
        b.MoveTo(10.3f, 120.7f).CubicBezierTo(5.1f, 30.2f, 90.9f, 2.4f, 130.2f, 60.8f)
            .QuadraticBezierTo(170.5f, 118.3f, 215.1f, 40.9f).CubicBezierTo(250.4f, 90.2f, 240.6f, 170.7f, 190.2f, 200.3f)
            .LineTo(120.9f, 150.1f).CubicBezierTo(80.2f, 240.9f, 20.8f, 200.4f, 10.3f, 120.7f).Close();
        b.MoveTo(100.4f, 110.2f).CubicBezierTo(120.6f, 90.5f, 150.2f, 100.7f, 140.3f, 130.9f).CubicBezierTo(130.2f, 150.4f, 105.7f, 140.1f, 100.4f, 110.2f).Close();
        return b.Build();
    }

    private static Path ThinSlanted() =>
        Path.Polygon([new Vector2(5.2f, 7.9f), new Vector2(280.7f, 241.3f), new Vector2(281.9f, 243.4f), new Vector2(6.1f, 8.6f)]);

    private static Path CircleP() => Path.Circle(140.37f, 120.61f, 90.43f);

    // A bow tie with a self-intersecting pentagram on top: even-odd leaves holes, non-zero fills them.
    private static Path SelfIntersecting()
    {
        var pts = new Vector2[5];
        for (int i = 0; i < 5; i++)
        {
            double a = (-Math.PI / 2) + (i * 4 * Math.PI / 5);
            pts[i] = new Vector2(140.3f + (float)(100.1 * Math.Cos(a)), 130.7f + (float)(100.1 * Math.Sin(a)));
        }

        return new PathBuilder().AddPath(Path.Polygon(pts)).AddPath(Path.Polygon([new Vector2(10.5f, 10.5f), new Vector2(100.7f, 200.3f), new Vector2(100.2f, 10.9f), new Vector2(10.9f, 200.8f)])).Build();
    }

    public static TheoryData<string> Shapes() => new() { "curvy", "thin", "circle", "self" };

    private static Path ShapeOf(string name) => name switch
    {
        "curvy" => Curvy(),
        "thin" => ThinSlanted(),
        "circle" => CircleP(),
        _ => SelfIntersecting(),
    };

    private static Canvas Background(int ax, int ay, int bx, int by)
    {
        var c = new Canvas(Math.Max(ax, bx) + RegionW + 200, Math.Max(ay, by) + RegionH + 200, PixelFormat.Rgba8);
        c.Clear(new Rgba32(250, 240, 225, 255));
        return c;
    }

    private static Rgba32[] Read(Canvas c, int x, int y)
    {
        var px = new Rgba32[RegionW * RegionH];
        c.CopyTo<Rgba32>(px, new ImageRect(x, y, RegionW, RegionH));
        return px;
    }

    private static Rgba32[] Read(Image c, int x, int y)
    {
        var px = new Rgba32[RegionW * RegionH];
        c.CopyPixelsTo<Rgba32>(px, new ImageRect(x, y, RegionW, RegionH));
        return px;
    }

    private static void SameBits(Rgba32[] a, Rgba32[] b, string what)
    {
        int bad = 0, first = -1;
        for (int i = 0; i < a.Length; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                bad++;
                if (first < 0)
                {
                    first = i;
                }
            }
        }

        Assert.True(bad == 0, $"{what}: {bad} pixels differ, first at ({first % RegionW}, {first / RegionW}): {(first >= 0 ? a[first] : default)} vs {(first >= 0 ? b[first] : default)}");
        Assert.Contains(a, p => !p.Equals(new Rgba32(250, 240, 225, 255))); // something was painted
    }

    private static Brush Gradient(int x, int y) =>
        Brush.LinearGradient(new Vector2(x + 12.25f, y + 8.5f), new Vector2(x + 262.75f, y + 231.125f),
            [new ColorStop(0f, new Rgba32(200, 20, 30, 255)), new ColorStop(0.45f, new Rgba32(240, 220, 20, 255)), new ColorStop(1f, new Rgba32(20, 60, 200, 255))]);

    private static readonly Rgba32 Ink = new(30, 60, 140, 255);

    [Theory]
    [MemberData(nameof(Moves))]
    public void CanvasFillWithTransformIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        foreach (string name in new[] { "curvy", "thin", "circle" })
        {
            Path p = ShapeOf(name);
            using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
            a.Fill(Ink, p, transform: Placement(ax, ay));
            b.Fill(Ink, p, transform: Placement(bx, by));
            SameBits(Read(a, ax, ay), Read(b, bx, by), name);
        }
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void EvenOddAndNonZeroSelfIntersectionAreTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        Path p = SelfIntersecting();
        foreach (IntersectionRule rule in new[] { IntersectionRule.NonZero, IntersectionRule.EvenOdd })
        {
            using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
            a.Fill(Ink, p, rule: rule, transform: Placement(ax, ay));
            b.Fill(Ink, p, rule: rule, transform: Placement(bx, by));
            SameBits(Read(a, ax, ay), Read(b, bx, by), rule.ToString());
        }
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void ImageFillIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        foreach (string name in new[] { "curvy", "self" })
        {
            Path p = ShapeOf(name);
            using Canvas ca = Background(ax, ay, bx, by), cb = Background(ax, ay, bx, by);
            Image a = ca.Snapshot().Fill(Brush.Solid(Ink), p, rule: IntersectionRule.EvenOdd, transform: Placement(ax, ay));
            Image b = cb.Snapshot().Fill(Brush.Solid(Ink), p, rule: IntersectionRule.EvenOdd, transform: Placement(bx, by));
            SameBits(Read(a, ax, ay), Read(b, bx, by), name);
        }
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void LinearGradientThatMovesWithThePathIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        Path p = Curvy();
        using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
        a.Fill(Gradient(ax, ay), p, transform: Placement(ax, ay));
        b.Fill(Gradient(bx, by), p, transform: Placement(bx, by));
        SameBits(Read(a, ax, ay), Read(b, bx, by), "gradient");
    }

    // Curved clip whose coordinates are multiples of 1/64, so building it at any whole-pixel offset is exact in a float.
    private static Path ClipAt(int x, int y) =>
        new PathBuilder().MoveTo(x + 80.25f, y + 125.5f).CubicBezierTo(x + 80.5f, y + 60.25f, x + 140.75f, y + 55.125f, x + 190.375f, y + 90.0625f)
            .CubicBezierTo(x + 240.5f, y + 130.75f, x + 200.25f, y + 200.5f, x + 150.125f, y + 195.875f)
            .QuadraticBezierTo(x + 90.5f, y + 190.25f, x + 80.25f, y + 125.5f).Close().Build();

    [Theory]
    [MemberData(nameof(Moves))]
    public void PathClipThatMovesWithThePathIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        // The clip is given in canvas coordinates (it is not moved by the transform), so it is built at each position.
        Path clipA = ClipAt(ax, ay), clipB = ClipAt(bx, by);
        Path p = Curvy();
        using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
        a.Fill(Ink, p, transform: Placement(ax, ay), clip: clipA);
        b.Fill(Ink, p, transform: Placement(bx, by), clip: clipB);
        SameBits(Read(a, ax, ay), Read(b, bx, by), "clip");
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void StrokeIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        Path p = Curvy();
        var pen = new Pen(Brush.Solid(Ink), 6.3f, StrokeJoin.Round, StrokeCap.Round);
        using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
        a.Draw(pen, p, transform: Placement(ax, ay));
        b.Draw(pen, p, transform: Placement(bx, by));
        SameBits(Read(a, ax, ay), Read(b, bx, by), "stroke");
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void AliasedFillIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        Path p = Curvy();
        using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
        a.Fill(Ink, p, antialias: false, transform: Placement(ax, ay));
        b.Fill(Ink, p, antialias: false, transform: Placement(bx, by));
        SameBits(Read(a, ax, ay), Read(b, bx, by), "aliased");
    }

    [Theory]
    [MemberData(nameof(Moves))]
    public void UnionCoverageIsTheSameAnywhere(int ax, int ay, int bx, int by)
    {
        // Many overlapping contours take the pixel-level union route for non-zero anti-aliased fills.
        Path p = Union();
        Assert.True(p.UnionCoverage);
        using Canvas a = Background(ax, ay, bx, by), b = Background(ax, ay, bx, by);
        a.Fill(Ink, p, transform: Placement(ax, ay));
        b.Fill(Ink, p, transform: Placement(bx, by));
        SameBits(Read(a, ax, ay), Read(b, bx, by), "union");
    }

    private static Path Union()
    {
        var b = new PathBuilder();
        for (int i = 0; i < 40; i++)
        {
            b.AddPath(Path.Circle(60.3f + (i * 4.1f), 100.2f + ((i % 7) * 9.3f), 38.7f + (i % 5)));
        }

        Path built = b.Build();
        return new Path(built.Verbs, built.Coords, unionCoverage: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(11)]
    [InlineData(111)]
    [InlineData(300)]
    [InlineData(4097)]
    public void AbsoluteCoordinatesBuiltAtTheOffsetGiveTheSamePixelsWhenTheyAreExact(int d)
    {
        // The caller moves the path itself: coordinates that are exact in a float (multiples of 1/64 here) shift exactly.
        Path Build(int dx, int dy)
        {
            var b = new PathBuilder();
            b.MoveTo(dx + 10.265625f, dy + 120.703125f).CubicBezierTo(dx + 5.109375f, dy + 30.21875f, dx + 90.90625f, dy + 2.40625f, dx + 130.203125f, dy + 60.8125f)
                .QuadraticBezierTo(dx + 170.5f, dy + 118.328125f, dx + 215.125f, dy + 40.90625f).LineTo(dx + 120.921875f, dy + 150.109375f).Close();
            return b.Build();
        }

        using Canvas a = Background(20, 20, 20 + d, 20 + d), b = Background(20, 20, 20 + d, 20 + d);
        a.Fill(Ink, Build(20, 20));
        b.Fill(Ink, Build(20 + d, 20 + d));
        SameBits(Read(a, 20, 20), Read(b, 20 + d, 20 + d), "absolute");
    }
}
