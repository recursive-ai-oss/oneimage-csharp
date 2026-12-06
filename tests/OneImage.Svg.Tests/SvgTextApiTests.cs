using System.Text;
using OneImage.Svg;

namespace OneImage.Svg.Tests;

/// <summary>Text boxes, the family alias hook and host-supplied faces.</summary>
public sealed class SvgTextApiTests
{
    private const string Ns = "xmlns='http://www.w3.org/2000/svg'";

    private static string FontPath(string file) => Path.Combine(AppContext.BaseDirectory, "testdata", "fonts", file);

    private static byte[] Regular => File.ReadAllBytes(FontPath("NotoSans-Subset-Regular.ttf"));

    private static byte[] Bold => File.ReadAllBytes(FontPath("NotoSans-Subset-Bold-kern.ttf"));

    private static SvgFontOptions Options()
    {
        var fonts = new SvgFontOptions { UseSystemFonts = false };
        fonts.AddFont(Regular);
        fonts.SetGenericFamily("serif", "Noto Sans");
        return fonts;
    }

    private static Rgba32[] Render(string family, SvgFontOptions fonts, string weight = "normal")
    {
        string svg = $"<svg {Ns} viewBox='0 0 100 50' width='100' height='50'><text x='5' y='35' font-size='30' font-family='{family}' font-weight='{weight}'>AB</text></svg>";
        var config = new ImageConfiguration().Add(new SvgFormat(null, fonts: fonts));
        return Image.Load(Encoding.UTF8.GetBytes(svg), new LoadOptions { Configuration = config }).ToArray<Rgba32>();
    }

    // ---- text boxes ----

    private static SvgElementBounds Measure(string body)
    {
        string svg = $"<svg {Ns} viewBox='0 0 200 100' width='200' height='100' font-family='Noto Sans'>{body}</svg>";
        return SvgElementBounds.Load(Encoding.UTF8.GetBytes(svg), new SvgFormat(null, fonts: Options()));
    }

    [Fact]
    public void TextAndTspanBoxesFollowTheTransformedGroup()
    {
        SvgElementBounds b = Measure("<g transform='translate(50 10) scale(2)'><text id='t' x='10' y='30' font-size='20'>A<tspan id='s'>BC</tspan></text></g>");

        Assert.True(b.TryGetBox("t", out SvgBox t));
        Assert.True(b.TryGetBox("s", out SvgBox s));

        // User space: the cells start at the text's x and are as tall as the font's ascent plus descent, around the baseline y=30.
        Assert.Equal(10, t.User.X, 6);
        Assert.True(t.User.Y < 30 && t.User.Bottom > 30);
        Assert.True(s.User.X > t.User.X);
        Assert.Equal(t.User.Right, s.User.Right, 6);
        Assert.Equal(t.User.Height, s.User.Height, 6);

        // Viewport space: translate(50 10) scale(2) applied to the same rectangle.
        Assert.Equal(50 + (2 * t.User.X), t.Viewport.X, 6);
        Assert.Equal(10 + (2 * t.User.Y), t.Viewport.Y, 6);
        Assert.Equal(2 * t.User.Width, t.Viewport.Width, 6);
        Assert.Equal(2 * t.User.Height, t.Viewport.Height, 6);
        Assert.Equal(50 + (2 * s.User.X), s.Viewport.X, 6);
    }

    [Fact]
    public void ARotatedTextHasAnUprightViewportBoxAroundTheTurnedCells()
    {
        SvgElementBounds b = Measure("<text id='t' x='50' y='50' font-size='20' transform='rotate(90 50 50)'>ABABAB</text>");
        Assert.True(b.TryGetBox("t", out SvgBox t));

        // The element's own transform is left out of the user box and put into the viewport box: the row of cells turns into a column.
        Assert.True(t.User.Width > t.User.Height);
        Assert.True(t.Viewport.Height > t.Viewport.Width);
        Assert.Equal(t.User.Width, t.Viewport.Height, 6);
    }

    [Fact]
    public void HandlesIdsAndHiddenText()
    {
        SvgElementBounds b = Measure(
            "<g><text id='a' x='5' y='20' font-size='10' opacity='0'>A</text></g><text id='h' x='5' y='40' font-size='10' visibility='hidden'>B</text>"
            + "<text id='n' x='5' y='60' font-size='10' display='none'>C</text><rect id='r' width='4' height='4'/>");

        // Opacity 0 and visibility hidden keep their geometry; display none has none.
        Assert.True(b.TryGetBox("a", out SvgBox a));
        Assert.True(a.User.Width > 0);
        Assert.True(b.TryGetBox("h", out _));
        Assert.False(b.TryGetBox("n", out _));
        Assert.True(b.TryGetBox("r", out _));
        Assert.False(b.TryGetBox("missing", out _));

        // Pre-order numbering: svg 0, g 1, a 2, h 3, n 4, r 5.
        Assert.True(b.TryGetNode("a", out int node));
        Assert.Equal(2, node);
        Assert.True(b.TryGetNode("r", out int rect));
        Assert.Equal(5, rect);
        Assert.True(b.TryGetBox(node, out SvgBox byNode));
        Assert.Equal(a, byNode);
        Assert.Equal([0, 1, 2, 3, 5], b.Elements.Select(e => e.Node));
        Assert.False(b.TryGetBox(99, out _));
    }

    // ---- alias hook ----

    [Fact]
    public void AnAliasMapsAFamilyNameToAHostFace()
    {
        SvgFontOptions plain = Options();
        Rgba32[] fallback = Render("Arial", plain);

        SvgFontOptions aliased = Options();
        aliased.AddFace("Host Face", Bold, 700);
        var asked = new List<string>();
        aliased.FamilyAlias = name =>
        {
            asked.Add(name);
            return name == "Arial" ? "Host Face" : null;
        };
        Rgba32[] viaAlias = Render("Arial", aliased);

        Assert.Contains("Arial", asked);
        Assert.NotEqual(fallback, viaAlias);

        // The alias draws what naming the face directly draws.
        SvgFontOptions direct = Options();
        direct.AddFace("Host Face", Bold, 700);
        Assert.Equal(viaAlias, Render("Host Face", direct));
    }

    [Fact]
    public void GenericFamiliesAreNotAliasedAndUnansweredNamesStayAsWritten()
    {
        SvgFontOptions fonts = Options();
        var asked = new List<string>();
        fonts.FamilyAlias = name =>
        {
            asked.Add(name);
            return null;
        };

        Rgba32[] viaSerif = Render("serif", fonts);
        Assert.DoesNotContain("serif", asked);
        Assert.Equal(Render("serif", Options()), viaSerif);
        Assert.Equal(Render("Noto Sans", Options()), Render("Noto Sans", fonts));
    }

    // ---- host faces ----

    [Fact]
    public void AHostFaceIsUsedByItsFamilyName()
    {
        var empty = new SvgFontOptions { UseSystemFonts = false };
        Assert.DoesNotContain(Render("Page Font", empty), p => p.A > 0);

        var fonts = new SvgFontOptions { UseSystemFonts = false };
        fonts.AddFace("Page Font", Regular);
        Assert.Contains(Render("page font", fonts), p => p.A > 0);

        // A face is not a fallback for other families.
        Assert.DoesNotContain(Render("Other", fonts), p => p.A > 0);
    }

    [Fact]
    public void FacesAreMatchedByWeightAndFontObjectsAreAccepted()
    {
        var both = new SvgFontOptions { UseSystemFonts = false };
        both.AddFace("Page Font", Regular, 400);
        both.AddFace("Page Font", Bold, 700);

        var onlyRegular = new SvgFontOptions { UseSystemFonts = false };
        onlyRegular.AddFace("Page Font", Regular, 400);
        var onlyBold = new SvgFontOptions { UseSystemFonts = false };
        onlyBold.AddFace("Page Font", Bold, 700);

        Assert.Equal(Render("Page Font", onlyRegular), Render("Page Font", both));
        Assert.Equal(Render("Page Font", onlyBold), Render("Page Font", both, "bold"));
        Assert.NotEqual(Render("Page Font", both), Render("Page Font", both, "bold"));

        var loaded = new SvgFontOptions { UseSystemFonts = false };
        var collection = new OneImage.Text.FontCollection();
        OneImage.Text.FontFamily family = collection.AddCollection(Bold)[0];
        loaded.AddFace("Page Font", family.CreateFont(12, family.GetAvailableStyles()[0]), 700);
        Assert.Equal(Render("Page Font", onlyBold), Render("Page Font", loaded));

        Assert.Throws<ArgumentOutOfRangeException>(() => both.AddFace("X", Regular, 0));
        Assert.Throws<ArgumentException>(() => both.AddFace(" ", Regular));
    }
}
