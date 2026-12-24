namespace OneImage.Metafile.Tests;

public sealed class MetafileHonestTests
{
    private static (Rgba32[] Pixels, int Width) Render(byte[] emf, int width)
    {
        var r = MetafileRenderTests.Render(emf, width: width, fonts: MetafileRenderTests.TestFonts());
        return (r.Pixels, r.Width);
    }

    [Fact]
    public void ALongPageOfTextIsDrawn()
    {
        // 240 lines of 400 small characters, 96,000 in all, on a page of 2,480 x 2,480 pixels.
        var emf = new EmfBuilder(2480).CreateFont(1, -10, "Noto Sans").Select(1);
        string line = string.Concat(Enumerable.Repeat("abcdefg ", 50));
        for (int i = 0; i < 240; i++)
        {
            emf.ExtTextOutW(line, 10, 10 * i);
        }

        var r = Render(emf.Build(), 2480);
        Assert.Contains(r.Pixels, p => p.A != 0);
    }

    [Fact]
    public void ManyClippedPartsAreDrawn()
    {
        // A report of 400 parts, each clipped to its own outline inside one page clip, then 300 outlines stacked one inside another.
        var emf = new EmfBuilder().CreateBrush(1, 0, EmfBuilder.Rgb(255, 0, 0)).Select(1);
        emf.BeginPath().Ellipse(0, 0, 99, 99).EndPath().SelectClipPath(5);
        for (int i = 0; i < 400; i++)
        {
            int x = 10 + (i % 20 * 4), y = 10 + (i / 20 * 4);
            emf.SaveDc().BeginPath().Ellipse(x, y, x + 3, y + 3).EndPath().SelectClipPath(1).Rectangle(0, 0, 99, 99).RestoreDc(-1);
        }

        var parts = Render(emf.Build(), 1000);
        Assert.Equal(new Rgba32(255, 0, 0, 255), parts.Pixels[(515 * parts.Width) + 515]);
        Assert.Equal(0, parts.Pixels[(500 * parts.Width) + 950].A);

        var stacked = new EmfBuilder().CreateBrush(1, 0, EmfBuilder.Rgb(255, 0, 0)).Select(1);
        for (int i = 0; i < 300; i++)
        {
            stacked.BeginPath().Ellipse(i / 10, i / 10, 99 - (i / 10), 99 - (i / 10)).EndPath().SelectClipPath(1);
        }

        var r = Render(stacked.Rectangle(0, 0, 99, 99).Build(), 1000);
        Assert.Equal(new Rgba32(255, 0, 0, 255), r.Pixels[(500 * r.Width) + 500]);
        Assert.Equal(0, r.Pixels[(100 * r.Width) + 100].A);
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(5000)]
    public void ManyThinDiagonalShapesAreDrawn(int count)
    {
        // A map or a plot: every shape's box is most of the picture, and it covers a sliver of it.
        var emf = new EmfBuilder(1000).CreateBrush(1, 0, EmfBuilder.Rgb(255, 0, 0)).Select(1).SelectStock(8);
        for (int i = 0; i < count; i++)
        {
            int at = i % 50;
            emf.Polygon(3, false, at, 0, at + 3, 0, 999, 996 - at, 999, 999 - at);
        }

        var r = Render(emf.Build(), 1000);
        Assert.Equal(new Rgba32(255, 0, 0, 255), r.Pixels[(500 * r.Width) + 525]);
    }

    [Fact]
    public void ReleasingDecodedPixelsDropsTheKeptSources()
    {
        // Image.ReleaseDecodedPixels reaches the decoder state through this interface.
        Assert.Contains(typeof(MetafileDecoder.State).GetInterfaces(), i => i.Name == "IReleasableDecoderState");
        var state = new MetafileDecoder.State();
        state.Sources.Add("bitmap", new object(), 9_000_000);
        state.ReleaseCached();
        Assert.Equal(0, state.Sources.Pixels);
        Assert.Null(state.Sources.Get("bitmap"));
    }
}
