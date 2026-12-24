namespace OneImage.Pdf.Tests;

/// <summary>Pages that paint the same pixels over and over, directly or through patterns and groups, are refused before drawing.</summary>
[Collection(LimitTests.CollectionName)]
public class PaintCostTests
{
    private static Rgba32[] Render(byte[] pdf, PdfRenderOptions? options = null) =>
        RenderTests.Load(pdf, options ?? new PdfRenderOptions { Dpi = 72 }).ToArray<Rgba32>();

    private static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, n));

    private static void Refused(byte[] pdf)
    {
        ImageLimitException ex = Assert.Throws<ImageLimitException>(() => Render(pdf));
        Assert.Contains("paint more than 1000 times", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SamePlacePaintedThousandsOfTimesIsRefused() => Refused(TestPdf.Page(Repeat("0 0 200 200 re f\n", 20_000)));

    [Fact]
    public void OrdinaryOverpaintIsDrawn()
    {
        Rgba32[] px = Render(TestPdf.Page(Repeat("1 0 0 rg 0 0 200 200 re f\n", 500)));
        Assert.Equal(new Rgba32(255, 0, 0, 255), px[(100 * 200) + 100]);
    }

    [Fact]
    public void LargePatternTilesBuiltAgainForEveryCellAreRefused()
    {
        // Forty patterns with a 2000-point period: more tile pixels than the cache keeps.
        var extra = new List<string>();
        var names = new System.Text.StringBuilder();
        var content = new System.Text.StringBuilder("/Pattern cs\n");
        for (int i = 0; i < 200; i++)
        {
            extra.Add(RegionTests.Obj("/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 2000 2000] /XStep 2000 /YStep 2000 /Resources << >>", "0 0 9 9 re f"));
            names.Append($"/P{i} {5 + i} 0 R ");
            content.Append($"/P{i} scn 0 0 200 200 re f\n");
        }

        Refused(TestPdf.Page(content.ToString(), $"/Pattern << {names}>>", extra: extra.ToArray()));
    }

    [Fact]
    public void ALayerForEachOfVeryManyGroupsIsRefused()
    {
        string form = RegionTests.Obj("/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Group << /S /Transparency /I true >>", "0 0 1 1 re f");
        Refused(TestPdf.Page(Repeat("/F Do\n", 40_000), "/XObject << /F 5 0 R >>", extra: new[] { form }));
    }

    [Fact]
    public void ThousandsOfThinDiagonalsAreDrawn()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 3000; i++)
        {
            int x = (i % 400) - 200;
            sb.Append($"{x} 0 m {x + 1} 0 l {x + 201} 200 l {x + 200} 200 l h f\n");
        }

        Assert.Contains(Render(TestPdf.Page(sb.ToString())), p => p.R < 64);
    }

    [Fact]
    public void ALongClipOutlineOverThousandsOfShapesIsDrawn()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 10_000; i++)
        {
            double a = i * Math.PI / 5000;
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"{100 + (90 * Math.Cos(a)):F3} {100 + (90 * Math.Sin(a)):F3} {(i == 0 ? 'm' : 'l')}\n");
        }

        sb.Append("h W n\n");
        for (int i = 0; i < 13_000; i++)
        {
            sb.Append($"{40 + (i % 119)} {40 + (i % 113)} 4 3 re f\n");
        }

        Assert.Contains(Render(TestPdf.Page(sb.ToString())), p => p == new Rgba32(0, 0, 0, 255));
    }
}
