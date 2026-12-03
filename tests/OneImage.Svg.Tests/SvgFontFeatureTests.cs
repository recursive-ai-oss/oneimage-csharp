using System.Text;
using OneImage.Svg;

namespace OneImage.Svg.Tests;

/// <summary>Variable-font axes, color glyph tables (COLR version 1, OpenType SVG, CBDT, sbix) and font choice in SVG text.</summary>
[Collection(SvgSerial.Name)]
public class SvgFontFeatureTests
{
    private const string Ns = SvgRenderTests.Ns;

    private static string FontPath(string file) => Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", file);

    private static ImageConfiguration Config()
    {
        var fonts = new SvgFontOptions { UseSystemFonts = false };
        foreach (string f in new[] { "NotoSans-Subset-Regular.ttf", "RobotoFlex.subset.ttf", "TwitterColorEmoji.subset.ttf", "NotoColorEmojiCBDT.subset.ttf", "NotoColorEmojiCOLR.subset.ttf", "CFF-and-SBIX.otf" })
        {
            fonts.AddFont(FontPath(f));
        }

        fonts.SetGenericFamily("serif", "Noto Sans");
        fonts.SetGenericFamily("sans-serif", "Noto Sans");
        return new ImageConfiguration().Add(new SvgFormat(fonts: fonts));
    }

    // A 200 x 100 document drawn at 1:1.
    private static Rgba32[] Render(string body, string attrs = "") =>
        Image.Load(Encoding.UTF8.GetBytes($"<svg {Ns} viewBox='0 0 200 100' width='200' height='100' {attrs}>{body}</svg>"), new LoadOptions { Configuration = Config() }).ToArray<Rgba32>();

    private static int Ink(Rgba32[] px) => px.Count(p => p.A > 128);

    private static int Colored(Rgba32[] px) => px.Count(p => p.A > 200 && Math.Max(p.R, Math.Max(p.G, p.B)) - Math.Min(p.R, Math.Min(p.G, p.B)) > 80);

    private static string Flex(string style, string extra = "") =>
        $"<text x='10' y='60' font-family='Roboto Flex' font-size='40' style=\"{style}\" {extra}>Wide</text>";

    [Fact]
    public void VariationSettingsChangeTheOutlinesAndAdvances()
    {
        Rgba32[] thin = Render(Flex("font-variation-settings: 'wght' 100"));
        Rgba32[] heavy = Render(Flex("font-variation-settings: 'wght' 900"));
        Rgba32[] narrow = Render(Flex("font-variation-settings: 'wdth' 25"));
        Rgba32[] wide = Render(Flex("font-variation-settings: 'wdth' 151"));
        Assert.True(Ink(heavy) > Ink(thin) * 1.5, $"{Ink(heavy)} vs {Ink(thin)}");
        int Right(Rgba32[] px) => Enumerable.Range(0, 200).Last(x => Enumerable.Range(0, 100).Any(y => px[(y * 200) + x].A > 128));
        Assert.True(Right(wide) > Right(narrow) + 40, $"{Right(wide)} vs {Right(narrow)}");
    }

    [Fact]
    public void FontPropertiesSetTheAxesAndExplicitSettingsWin()
    {
        Assert.Equal(Render(Flex("font-variation-settings: 'wght' 700")), Render(Flex("", "font-weight='700'")));
        Assert.Equal(Render(Flex("font-variation-settings: 'wdth' 75")), Render(Flex("", "font-stretch='75%'")));
        Assert.Equal(Render(Flex("font-variation-settings: 'wdth' 75")), Render(Flex("", "font-stretch='condensed'")));
        Assert.Equal(Render(Flex("font-variation-settings: 'slnt' -10")), Render(Flex("", "font-style='oblique 10deg'")));
        Assert.Equal(Render(Flex("font-variation-settings: 'wght' 100")), Render(Flex("font-variation-settings: 'wght' 100", "font-weight='bold'")));
        Assert.NotEqual(Render(Flex("")), Render(Flex("font-optical-sizing: none")));
        Assert.NotEqual(Render(Flex("")), Render(Flex("font-variation-settings: 'opsz' 144")));
    }

    [Fact]
    public void VariationSettingsLeaveStaticFontsAlone()
    {
        string text = "<text x='10' y='60' font-family='Noto Sans' font-size='40' style=\"{0}\">Wide</text>";
        Assert.Equal(Render(string.Format(text, string.Empty)), Render(string.Format(text, "font-variation-settings: 'wght' 900; font-stretch: 50%")));
    }

    [Theory]
    [InlineData("Twitter Color Emoji", "\U0001F600")]
    [InlineData("Noto Color Emoji", "\U0001F600")]
    [InlineData("Noto Color Emoji COLR", "\U0001F436")]
    [InlineData("CFF Outlines and SBIX", "A")]
    public void ColorGlyphTablesAreDrawnInColor(string family, string text)
    {
        Rgba32[] px = Render($"<text x='50' y='80' font-family='{family}' font-size='64' fill='black'>{text}</text>");
        Assert.True(Colored(px) > 300, $"{family}: {Colored(px)} colored pixels");
    }

    [Fact]
    public void ColorGlyphsFollowTheTextTransformAndOpacity()
    {
        Rgba32[] plain = Render("<text x='50' y='80' font-family='Twitter Color Emoji' font-size='64'>\U0001F600</text>");
        Rgba32[] half = Render("<text x='50' y='80' font-family='Twitter Color Emoji' font-size='64' opacity='0.5'>\U0001F600</text>");
        Rgba32[] moved = Render("<text x='0' y='80' transform='translate(50 0)' font-family='Twitter Color Emoji' font-size='64'>\U0001F600</text>");
        Assert.Equal(plain, moved);
        Assert.True(half.Max(p => p.A) < 140 && plain.Max(p => p.A) == 255);
    }

    [Fact]
    public void ColorGlyphsStayInsideTheirClip()
    {
        Rgba32[] px = Render("<clipPath id='c'><rect x='0' y='0' width='70' height='100'/></clipPath><g clip-path='url(#c)'><text x='50' y='80' font-family='Twitter Color Emoji' font-size='64'>\U0001F600</text></g>");
        Assert.True(Colored(px) > 100);
        for (int y = 0; y < 100; y++)
        {
            for (int x = 70; x < 200; x++)
            {
                Assert.Equal(0, px[(y * 200) + x].A);
            }
        }
    }

    [Fact]
    public void AFontOfOnlyPicturesLoads()
    {
        var fonts = new SvgFontOptions();
        Assert.Contains("Noto Color Emoji", fonts.AddFont(FontPath("NotoColorEmojiCBDT.subset.ttf")));
    }

    [Fact]
    public void AListWithNoFontAvailableUsesTheDefaultFamily()
    {
        Rgba32[] missing = Render("<text x='10' y='60' font-family='No Such Family' font-size='40'>Text</text>");
        Rgba32[] serif = Render("<text x='10' y='60' font-family='serif' font-size='40'>Text</text>");
        Assert.Equal(serif, missing);
    }

    [Fact]
    public void TheFontShorthandIsAStylePropertyNotAnAttribute()
    {
        Rgba32[] plain = Render("<text x='10' y='60' font-family='Noto Sans' font-size='20'>Text</text>");
        Assert.Equal(plain, Render("<text x='10' y='60' font-family='Noto Sans' font-size='20' font='bold italic 64 Noto Sans'>Text</text>"));
        Assert.NotEqual(plain, Render("<text x='10' y='60' font-family='Noto Sans' font-size='20' style='font: 40px Noto Sans'>Text</text>"));
    }
}
