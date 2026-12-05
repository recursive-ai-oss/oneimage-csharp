using System.Numerics;
using OneImage.Drawing;
using Xunit;
using IntersectionRule = OneImage.Drawing.IntersectionRule;
using Path = OneImage.Drawing.Path;

namespace OneImage.Tests.Drawing;

/// <summary>
/// A shape's pixels must not depend on what else is in the same path: a glyph filled inside a whole line of text, a line far to
/// its left in the same path, must come out as it does when filled alone. Paths here are built at absolute positions in floats,
/// the way text layout hands them over.
/// </summary>
public class PathCompositionInvarianceTests
{
    private const int RegionW = 44, RegionH = 50;
    private static readonly Rgba32 Paper = new(250, 240, 225, 255);
    private static readonly Rgba32 Ink = new(30, 60, 140, 255);

    private static Matrix3x2 Place(float x, float y, float scale) => Matrix3x2.CreateScale(scale, -scale) * Matrix3x2.CreateTranslation(x, y);

    // A glyph-like outline in font units: curves, a counter, a corner.
    private static void Glyph(PathBuilder b, Matrix3x2 m)
    {
        Vector2 P(float x, float y) => Vector2.Transform(new Vector2(x, y), m);
        Vector2 a = P(100, 20), b1 = P(40, 400), c = P(300, 900), d = P(700, 880), e = P(900, 500), f = P(760, 40), g = P(500, 60);
        b.MoveTo(a.X, a.Y).CubicBezierTo(b1.X, b1.Y, c.X, c.Y, d.X, d.Y).QuadraticBezierTo(e.X, e.Y, f.X, f.Y).LineTo(g.X, g.Y).Close();
        Vector2 h = P(350, 200), i = P(420, 650), j = P(560, 640), k = P(600, 220);
        b.MoveTo(h.X, h.Y).LineTo(k.X, k.Y).QuadraticBezierTo(j.X, j.Y, i.X, i.Y).Close();
    }

    public static TheoryData<float, float, float> Cases()
    {
        var d = new TheoryData<float, float, float>();
        foreach (float x in new[] { 300.5f, 685.8125f, 1500.73f, 4000.19f })
        {
            foreach (float scale in new[] { 0.0156f, 0.0234375f, 0.0198f })
            {
                d.Add(x, 61f + (scale * 1000f), scale);
            }
        }

        return d;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void GlyphIsTheSameAloneAndInsideALongerPath(float x, float y, float scale)
    {
        var alone = new PathBuilder();
        Glyph(alone, Place(x, y, scale));

        var line = new PathBuilder();
        for (int i = 0; i < 12; i++)
        {
            Glyph(line, Place(8 + (i * 17.3125f), y + (i % 3 * 0.5f), scale));
        }

        Glyph(line, Place(x, y, scale));
        Path a = alone.Build(), b = line.Build();

        int rx = Math.Max(0, (int)x - 6);
        int ry = Math.Max(0, (int)y - 35);
        Rgba32[] pa = Paint(a, rx, ry), pb = Paint(b, rx, ry);
        int bad = 0;
        for (int i = 0; i < pa.Length; i++)
        {
            if (!pa[i].Equals(pb[i]))
            {
                bad++;
            }
        }

        Assert.True(bad == 0, $"{bad} pixels differ at x={x} scale={scale}");
        Assert.Contains(pa, p => !p.Equals(Paper));
    }

    private static Rgba32[] Paint(Path p, int rx, int ry)
    {
        using var canvas = new Canvas(Math.Max(1, rx + RegionW + 4), ry + RegionH + 4, PixelFormat.Rgba8);
        canvas.Clear(Paper);
        canvas.Fill(Ink, p, rule: IntersectionRule.NonZero);
        var px = new Rgba32[RegionW * RegionH];
        canvas.CopyTo<Rgba32>(px, new ImageRect(rx, ry, RegionW, RegionH));
        return px;
    }
}
