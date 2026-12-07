using Xunit;

namespace OneImage.Tests.Effects;

/// <summary>Bokeh blur must not darken: bright points bloom into soft discs, flat areas stay flat and no mass is lost.</summary>
[Collection(MemoryMeasurement.Name)]
public class BokehNoHaloTests
{
    private static Image Lights() =>
        Image.Load(Path.Combine(AppContext.BaseDirectory, "testdata", "png", "bokeh-lights.png"));

    [Fact]
    public void OneComponentBesideALightIsNotBlackened()
    {
        Rgba32[] soft = Lights().BokehBlur(radius: 20, components: 1).ToArray<Rgba32>();
        Rgba32 p = soft[(35 * 360) + 35];
        // The background is (10,15,25); a soft blob only adds light there.
        Assert.True(p.R >= 10 && p.G >= 15 && p.B >= 25, $"pixel (35,35) is {p}");
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(1, 20)]
    [InlineData(2, 12)]
    [InlineData(3, 7)]
    [InlineData(4, 20)]
    [InlineData(5, 9)]
    [InlineData(6, 33)]
    public void UniformImagesStayUniformAtEveryEdge(int components, int radius)
    {
        foreach (EdgeMode edge in new[] { EdgeMode.Clamp, EdgeMode.Mirror })
        {
            foreach (double gamma in new[] { 1.0, 3.0 })
            {
                var px = new Rgba32[70 * 50];
                Array.Fill(px, new Rgba32(10, 15, 25, 255));
                Image img = Image.FromPixels<Rgba32>(px, 70, 50);
                Rgba32[] r = img.BokehBlur(radius, components, gamma, edge).ToArray<Rgba32>();
                foreach (Rgba32 q in r)
                {
                    Assert.True(Math.Abs(q.R - 10) <= 1 && Math.Abs(q.G - 15) <= 1 && Math.Abs(q.B - 25) <= 1 && q.A == 255, $"c={components} r={radius} {edge} g={gamma}: {q}");
                }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void BlurKeepsTheMeanOfALightOnADarkBackground(int components)
    {
        // At gamma 1 the kernel sums to one, so away from the edges the mean is conserved up to the clamp of ringing.
        const int S = 121;
        var px = new Gray8[S * S];
        for (int y = 55; y <= 65; y++)
        {
            for (int x = 55; x <= 65; x++)
            {
                px[(y * S) + x] = new Gray8(255);
            }
        }

        Gray8[] r = Image.FromPixels<Gray8>(px, S, S).BokehBlur(24, components, 1).ToArray<Gray8>();
        double before = 0;
        double after = 0;
        for (int i = 0; i < px.Length; i++)
        {
            before += px[i].V;
            after += r[i].V;
        }

        Assert.InRange(after / before, 0.97, 1.03);
        // A positive kernel never leaves the dark background below the 8-bit rounding of zero.
        if (components == 1)
        {
            Assert.True(r[(5 * S) + 5].V == 0 && r[(60 * S) + 60].V > 0);
        }
    }

    [Fact]
    public void OneComponentTilesAgreeWithAWholeRender()
    {
        Rgba32[] full = Lights().BokehBlur(20, 1).ToArray<Rgba32>();
        var r = new ImageRect(100, 90, 130, 120);
        Rgba32[] part = new Rgba32[r.Width * r.Height];
        Lights().BokehBlur(20, 1).CopyPixelsTo<Rgba32>(part, r);
        for (int y = 0; y < r.Height; y++)
        {
            for (int x = 0; x < r.Width; x++)
            {
                Assert.Equal(full[((r.Y + y) * 360) + r.X + x], part[(y * r.Width) + x]);
            }
        }
    }
}
