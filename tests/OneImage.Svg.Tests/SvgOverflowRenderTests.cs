using System.Text;
using OneImage.Svg;

namespace OneImage.Svg.Tests;

/// <summary>Rendering outside the root viewport when the root's overflow is visible.</summary>
public sealed class SvgOverflowRenderTests
{
    private const string Ns = "xmlns='http://www.w3.org/2000/svg'";

    // A circle whose stroke reaches 15 px beyond the 100x100 viewport on every side.
    private static string Circle(string rootAttrs = "", string head = "") =>
        $"<svg {Ns} width='100' height='100' viewBox='0 0 100 100' {rootAttrs}>{head}<circle cx='50' cy='50' r='60' fill='none' stroke='#c00' stroke-width='10'/></svg>";

    private static SvgOverflowRender Load(string svg) => SvgOverflowRender.Load(Encoding.UTF8.GetBytes(svg));

    private static Rgba32[] Pixels(Image image) => image.ToArray<Rgba32>();

    private static Rgba32 At(Rgba32[] p, int width, int x, int y) => p[(y * width) + x];

    [Fact]
    public void VisibleRootPaintsOutsideTheViewportAndDefaultRootDoesNot()
    {
        // Output pixel (-10, 50) is 60 from the circle's center: on its stroke (55..65), outside the viewport.
        var region = new ImageRect(-20, -20, 140, 140);
        foreach (string svg in new[]
        {
            Circle("overflow='visible'"),
            Circle("style='overflow: visible'"),
            Circle(head: "<style>svg { overflow: visible }</style>"),
            Circle("overflow='auto'"),
        })
        {
            SvgOverflowRender r = Load(svg);
            Assert.True(r.OverflowVisible);
            Rgba32[] p = Pixels(r.Render(100, 100, region));
            Assert.Equal(255, At(p, 140, 10, 70).A);
            Assert.Equal(255, At(p, 140, 70, 10).A);
            Assert.Equal(255, At(p, 140, 130, 70).A);
            Assert.Equal(255, At(p, 140, 70, 130).A);
            Assert.Equal(0, At(p, 140, 70, 70).A);
        }

        SvgOverflowRender clipped = Load(Circle());
        Assert.False(clipped.OverflowVisible);
        Rgba32[] c = Pixels(clipped.Render(100, 100, region));
        Assert.Equal(0, At(c, 140, 10, 70).A);
        Assert.Equal(0, At(c, 140, 130, 70).A);
        Assert.All(c.Where((_, i) => i % 140 < 20 || i % 140 >= 120 || i / 140 < 20 || i / 140 >= 120), px => Assert.Equal(0, px.A));
        Assert.Equal(255, At(c, 140, 30, 30).A);

        // Forcing draws outside whatever the document says.
        Rgba32[] forced = Pixels(clipped.Render(100, 100, region, forceVisible: true));
        Assert.Equal(255, At(forced, 140, 10, 70).A);

        // The ordinary load, like the root without the option, is clipped to the viewport.
        Image loaded = Image.Load(Encoding.UTF8.GetBytes(Circle("overflow='visible'")), SvgRenderTests.Options);
        Assert.Equal((100, 100), (loaded.Width, loaded.Height));
    }

    [Fact]
    public void PaintedBoundsAreTheShapePlusItsStroke()
    {
        SvgOverflowRender r = Load(Circle("overflow='visible'"));
        SvgRect b = r.GetPaintedBounds();

        // Exact ink: center 50, radius 60 + half the stroke = 65.
        Assert.True(b.X <= -15 && b.X > -17.5, $"x {b.X}");
        Assert.True(b.Y <= -15 && b.Y > -17.5, $"y {b.Y}");
        Assert.True(b.Right >= 115 && b.Right < 117.5, $"right {b.Right}");
        Assert.True(b.Bottom >= 115 && b.Bottom < 117.5, $"bottom {b.Bottom}");

        // At twice the size the pixel bounds double (rounded outward).
        ImageRect px = r.GetPaintedPixelBounds(200, 200);
        Assert.True(px.X <= -30 && px.X >= -35);
        Assert.True(px.Right >= 230 && px.Right <= 235);

        // Not visible: cut to the viewport, unless forced.
        SvgOverflowRender hidden = Load(Circle());
        Assert.Equal(new SvgRect(0, 0, 100, 100), hidden.GetPaintedBounds());
        Assert.Equal(b.X, hidden.GetPaintedBounds(forceVisible: true).X);

        // Nothing painted.
        Assert.Equal(new SvgRect(0, 0, 0, 0), Load($"<svg {Ns} width='10' height='10'/>").GetPaintedBounds());
    }

    [Fact]
    public void PaintedPixelBoundsCoverAllTheInkAndRendersEqualWholeRenders()
    {
        SvgOverflowRender r = Load(Circle("overflow='visible'"));
        ImageRect area = r.GetPaintedPixelBounds(100, 100);
        Image whole = r.Render(100, 100, area);
        Rgba32[] w = Pixels(whole);
        Assert.Equal((area.Width, area.Height), (whole.Width, whole.Height));

        // Nothing on the border ring of the painted area beyond anti-aliasing slack.
        for (int i = 0; i < area.Width; i++)
        {
            Assert.True(At(w, area.Width, i, 0).A <= 2 && At(w, area.Width, i, area.Height - 1).A <= 2);
        }

        // Any sub-rectangle outside the viewport equals the same pixels cut from the whole render.
        foreach (ImageRect sub in new[]
        {
            new ImageRect(-16, -16, 20, 20),
            new ImageRect(-16, 40, 30, 7),
            new ImageRect(95, 60, 21, 33),
            new ImageRect(-5, 100, 111, 16),
            new ImageRect(1, 1, 1, 1),
        })
        {
            Rgba32[] part = Pixels(r.Render(100, 100, sub));
            for (int y = 0; y < sub.Height; y++)
            {
                for (int x = 0; x < sub.Width; x++)
                {
                    Assert.Equal(At(w, area.Width, sub.X + x - area.X, sub.Y + y - area.Y), part[(y * sub.Width) + x]);
                }
            }
        }

        // Inside the viewport it is the pixels an ordinary load gives.
        Rgba32[] loaded = Pixels(Image.Load(Encoding.UTF8.GetBytes(Circle("overflow='visible'")), SvgRenderTests.Options));
        Rgba32[] inside = Pixels(r.Render(100, 100, new ImageRect(0, 0, 100, 100)));
        Assert.Equal(loaded, inside);

        // And at another scale.
        Rgba32[] big = Pixels(r.Render(250, 250, new ImageRect(-90, 100, 100, 50)));
        Rgba32[] bigWhole = Pixels(r.Render(250, 250, new ImageRect(-100, -100, 450, 450)));
        for (int y = 0; y < 50; y++)
        {
            for (int x = 0; x < 100; x++)
            {
                Assert.Equal(bigWhole[((200 + y) * 450) + 10 + x], big[(y * 100) + x]);
            }
        }
    }

    [Fact]
    public void NestedSvgFollowsItsOwnOverflow()
    {
        string Nested(string attrs) =>
            $"<svg {Ns} width='100' height='100' overflow='visible'><svg x='40' y='40' width='20' height='20' {attrs}><rect x='-30' y='-30' width='80' height='80' fill='#00f'/></svg></svg>";

        // Without overflow the nested viewport clips its content to 40..60.
        Rgba32[] clip = Pixels(Load(Nested("")).Render(100, 100, new ImageRect(0, 0, 100, 100)));
        Assert.Equal(255, At(clip, 100, 50, 50).A);
        Assert.Equal(0, At(clip, 100, 30, 50).A);
        Assert.Equal(0, At(clip, 100, 50, 30).A);

        Rgba32[] vis = Pixels(Load(Nested("overflow='visible'")).Render(100, 100, new ImageRect(0, 0, 100, 100)));
        Assert.Equal(255, At(vis, 100, 30, 50).A);
        Assert.Equal(255, At(vis, 100, 50, 30).A);
        Assert.Equal(0, At(vis, 100, 5, 50).A);
    }

    [Fact]
    public void InvalidArgumentsAndLimitsAreTyped()
    {
        SvgOverflowRender r = Load(Circle("overflow='visible'"));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Render(0, 100, new ImageRect(0, 0, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => r.Render(100, 100, new ImageRect(0, 0, 0, 1)));
        Assert.Throws<ImageLimitException>(() => r.Render(100, 100, new ImageRect(0, 0, 60000, 60000)));
    }
}
