using System.Text;

namespace OneImage.Svg.Tests;

/// <summary>
/// <c>display: contents</c>: an unboxed element's children draw in its place without its own effects;
/// on elements that cannot be unboxed it acts like <c>display: none</c>.
/// </summary>
[Collection(SvgSerial.Name)]
public class SvgDisplayContentsTests
{
    private const string Ns = SvgRenderTests.Ns;

    private static Rgba32[] Render(string body, string rootAttrs = "") =>
        SvgRenderTests.Pixels($"<svg {Ns} viewBox='0 0 20 20' {rootAttrs}>{body}</svg>", 20);

    private static void Same(string expectedBody, string actualBody, string rootAttrs = "") =>
        Assert.Equal(Render(expectedBody, rootAttrs), Render(actualBody, rootAttrs));

    private const string Green = "<rect x='4' y='4' width='12' height='12' fill='green'/>";

    [Theory]
    [InlineData("display='contents'")]
    [InlineData("style='display:contents'")]
    public void AGroupDrawsItsChildrenWithoutItsOwnEffects(string how)
    {
        Same(Green, $"<clipPath id='c'><rect width='5' height='5'/></clipPath><g {how} opacity='0.3' transform='translate(5 5)' clip-path='url(#c)'>{Green}</g>");
    }

    [Fact]
    public void AGroupStillPassesInheritedPropertiesOn()
    {
        Same("<rect x='4' y='4' width='12' height='12' fill='red'/>", "<g display='contents' fill='red'><rect x='4' y='4' width='12' height='12'/></g>");
    }

    [Fact]
    public void AStyleSheetCanUnbox()
    {
        Same(Green, $"<style>.u {{ display: contents }}</style><g class='u' opacity='0.2'>{Green}</g>");
    }

    [Fact]
    public void AnUnboxedGroupIsNotNone()
    {
        Assert.NotEqual(Render(string.Empty), Render($"<g display='contents'>{Green}</g>"));
        Same(string.Empty, $"<g display='none'>{Green}</g>");
    }

    [Fact]
    public void ANestedSvgDrawsWithoutItsViewportOrClip()
    {
        Same(Green, $"<svg display='contents' x='10' y='10' width='3' height='3' viewBox='0 0 100 100' opacity='0.2'>{Green}</svg>");
    }

    [Fact]
    public void TheOutermostSvgActsLikeNone()
    {
        Assert.All(Render(Green, "display='contents'"), p => Assert.Equal(0, p.A));
    }

    [Fact]
    public void AUseDrawsItsTargetWithoutItsOwnEffects()
    {
        const string defs = "<defs><rect id='r' x='4' y='4' width='12' height='12' fill='green'/></defs>";
        Same(defs + Green, defs + "<use href='#r' display='contents' x='5' y='5' opacity='0.3' transform='translate(4 4)'/>");
    }

    [Fact]
    public void AUseWithoutDisplayContentsKeepsItsEffects()
    {
        const string defs = "<defs><rect id='r' x='4' y='4' width='12' height='12' fill='green'/></defs>";
        Assert.NotEqual(Render(defs + Green), Render(defs + "<use href='#r' opacity='0.3'/>"));
    }

    [Theory]
    [InlineData("rect")]
    [InlineData("circle")]
    public void AShapeActsLikeNone(string kind)
    {
        string shape = kind == "rect" ? "<rect x='4' y='4' width='12' height='12'" : "<circle cx='10' cy='10' r='6'";
        Same(string.Empty, shape + " display='contents'/>");
    }

    // ---- text ----

    private static string FontPath(string file) => Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", file);

    private static Rgba32[] RenderText(string body)
    {
        var fonts = new SvgFontOptions { UseSystemFonts = false };
        fonts.AddFont(FontPath("NotoSans-Subset-Regular.ttf"));
        fonts.SetGenericFamily("sans-serif", "Noto Sans");
        var config = new ImageConfiguration().Add(new SvgFormat(null, fonts: fonts));
        string svg = $"<svg {Ns} viewBox='0 0 100 50' width='100' height='50' font-family='Noto Sans'>{body}</svg>";
        return Image.Load(Encoding.UTF8.GetBytes(svg), new LoadOptions { Configuration = config }).ToArray<Rgba32>();
    }

    [Fact]
    public void ATextElementActsLikeNone()
    {
        Rgba32[] drawn = RenderText("<text x='10' y='30' font-size='20'>Hi</text>");
        Assert.Contains(drawn, p => p.A > 0);
        Assert.Equal(RenderText(string.Empty), RenderText("<text x='10' y='30' font-size='20' display='contents'>Hi</text>"));
    }

    [Fact]
    public void ATspanKeepsItsCharactersButLosesItsOwnEffects()
    {
        Rgba32[] plain = RenderText("<text x='10' y='30' font-size='20'>A<tspan fill='red'>B</tspan>C</text>");
        Assert.Equal(plain, RenderText("<text x='10' y='30' font-size='20'>A<tspan display='contents' fill='red' opacity='0.3' dx='9' dy='-7' rotate='30'>B</tspan>C</text>"));
    }

    [Fact]
    public void ATspanWithDisplayNoneDropsItsCharacters()
    {
        Assert.NotEqual(
            RenderText("<text x='10' y='30' font-size='20'>A<tspan>B</tspan>C</text>"),
            RenderText("<text x='10' y='30' font-size='20'>A<tspan display='none'>B</tspan>C</text>"));
    }
}
