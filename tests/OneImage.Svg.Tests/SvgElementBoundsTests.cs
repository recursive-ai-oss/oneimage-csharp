using System.Text;
using OneImage.Svg;

namespace OneImage.Svg.Tests;

/// <summary>Bounding boxes of shapes, groups, <c>use</c>, nested <c>svg</c> and images.</summary>
public sealed class SvgElementBoundsTests
{
    private const string Ns = "xmlns='http://www.w3.org/2000/svg'";

    private static SvgElementBounds Measure(string body) =>
        SvgElementBounds.Load(Encoding.UTF8.GetBytes($"<svg {Ns} viewBox='0 0 200 100' width='200' height='100'>{body}</svg>"), new SvgFormat(null, fonts: new SvgFontOptions { UseSystemFonts = false }));

    private static SvgBox Box(SvgElementBounds b, string id)
    {
        Assert.True(b.TryGetBox(id, out SvgBox box), id);
        return box;
    }

    private static void Same(SvgRect expected, SvgRect actual)
    {
        Assert.Equal(expected.X, actual.X, 4);
        Assert.Equal(expected.Y, actual.Y, 4);
        Assert.Equal(expected.Width, actual.Width, 4);
        Assert.Equal(expected.Height, actual.Height, 4);
    }

    [Fact]
    public void ShapesInATransformedGroupHaveUserAndViewportBoxes()
    {
        SvgElementBounds b = Measure(
            "<g id='g' transform='translate(10 20) scale(2)'><rect id='r' x='5' y='5' width='10' height='20' stroke='red' stroke-width='8'/>"
            + "<circle id='c' cx='50' cy='50' r='10'/><path id='p' d='M0 0 L10 0 L10 10' transform='translate(100 0)'/></g>");

        // Fill geometry only: the stroke adds nothing. User space leaves the element's own transform out.
        Same(new SvgRect(5, 5, 10, 20), Box(b, "r").User);
        Same(new SvgRect(20, 30, 20, 40), Box(b, "r").Viewport);
        Same(new SvgRect(40, 40, 20, 20), Box(b, "c").User);
        Same(new SvgRect(90, 100, 40, 40), Box(b, "c").Viewport);
        Same(new SvgRect(0, 0, 10, 10), Box(b, "p").User);
        Same(new SvgRect(210, 20, 20, 20), Box(b, "p").Viewport);
    }

    [Fact]
    public void AGroupIsTheUnionOfItsChildrenEachInTheGroupsSpace()
    {
        SvgElementBounds b = Measure(
            "<g id='g' transform='translate(10 0)'><rect width='10' height='10'/><rect id='m' x='30' y='40' width='10' height='10' transform='translate(5 5)'/></g>"
            + "<g id='turn' transform='rotate(90)'><rect width='10' height='20'/></g><g id='empty'/>");

        Same(new SvgRect(0, 0, 45, 55), Box(b, "g").User);
        Same(new SvgRect(10, 0, 45, 55), Box(b, "g").Viewport);

        // A rotated group: the user box is unturned, the viewport box is the upright bounds of the turned one.
        Same(new SvgRect(0, 0, 10, 20), Box(b, "turn").User);
        Same(new SvgRect(-20, 0, 20, 10), Box(b, "turn").Viewport);
        Assert.False(b.TryGetBox("empty", out _));

        // The root is the union of everything, in viewBox units.
        Assert.True(b.TryGetBox(0, out SvgBox root));
        Same(new SvgRect(-20, 0, 75, 55), root.User);
    }

    [Fact]
    public void UseIsTheReferencedContentMovedByItsOffset()
    {
        SvgElementBounds b = Measure("<defs><rect id='r' x='1' y='2' width='10' height='10'/></defs><use id='u' href='#r' x='30' y='40' transform='translate(100 0)'/>");

        Same(new SvgRect(31, 42, 10, 10), Box(b, "u").User);
        Same(new SvgRect(131, 42, 10, 10), Box(b, "u").Viewport);

        // The referenced element reports the instance that was drawn.
        Same(new SvgRect(1, 2, 10, 10), Box(b, "r").User);
        Same(new SvgRect(131, 42, 10, 10), Box(b, "r").Viewport);
    }

    [Fact]
    public void AnUnreferencedDefinitionHasNoBox()
    {
        SvgElementBounds b = Measure("<defs><rect id='r' width='10' height='10'/><g id='g'><rect width='5' height='5'/></g></defs>");
        Assert.False(b.TryGetBox("r", out _));
        Assert.False(b.TryGetBox("g", out _));
    }

    [Fact]
    public void ANestedSvgIsMeasuredInsideItsViewBox()
    {
        SvgElementBounds b = Measure("<svg id='n' x='10' y='20' width='100' height='50' viewBox='0 0 10 5'><rect id='c' width='4' height='2'/></svg>");

        // Inside the nested svg, content is in its viewBox units; the viewport box has x, y and the scale of 10 applied.
        Same(new SvgRect(0, 0, 4, 2), Box(b, "n").User);
        Same(new SvgRect(10, 20, 40, 20), Box(b, "n").Viewport);
        Same(new SvgRect(0, 0, 4, 2), Box(b, "c").User);
        Same(new SvgRect(10, 20, 40, 20), Box(b, "c").Viewport);

        // The root sees the nested svg through that mapping.
        Assert.True(b.TryGetBox(0, out SvgBox root));
        Same(new SvgRect(10, 20, 40, 20), root.User);
    }

    [Fact]
    public void HiddenAndTransparentElementsHaveBoxesAndDisplayNoneHasNone()
    {
        SvgElementBounds b = Measure(
            "<rect id='v' width='10' height='10' visibility='hidden'/><rect id='o' x='20' width='10' height='10' opacity='0'/>"
            + "<g id='go' opacity='0' transform='translate(0 50)'><rect id='in' width='10' height='10'/></g>"
            + "<rect id='n' x='40' width='10' height='10' display='none'/><g id='gn' display='none'><rect id='gi' width='10' height='10'/></g>"
            + "<rect id='fill' x='60' width='10' height='10' fill='none'/>");

        Same(new SvgRect(0, 0, 10, 10), Box(b, "v").User);
        Same(new SvgRect(20, 0, 10, 10), Box(b, "o").User);
        Same(new SvgRect(0, 0, 10, 10), Box(b, "go").User);
        Same(new SvgRect(0, 50, 10, 10), Box(b, "go").Viewport);
        Same(new SvgRect(0, 50, 10, 10), Box(b, "in").Viewport);
        Same(new SvgRect(60, 0, 10, 10), Box(b, "fill").User);
        Assert.False(b.TryGetBox("n", out _));
        Assert.False(b.TryGetBox("gn", out _));
        Assert.False(b.TryGetBox("gi", out _));
    }

    [Fact]
    public void ImagesLinksAndSwitchesHaveBoxes()
    {
        SvgElementBounds b = Measure(
            "<a id='a'><image id='i' x='5' y='6' width='20' height='10' href='data:image/png;base64,AAAA'/></a>"
            + "<switch id='s' transform='translate(100 0)'><rect id='first' width='4' height='4' systemLanguage='xx'/><rect id='second' x='1' width='4' height='4'/></switch>");

        Same(new SvgRect(5, 6, 20, 10), Box(b, "i").User);
        Same(new SvgRect(5, 6, 20, 10), Box(b, "a").User);
        Same(new SvgRect(1, 0, 4, 4), Box(b, "s").User);
        Same(new SvgRect(101, 0, 4, 4), Box(b, "s").Viewport);
        Assert.False(b.TryGetBox("first", out _));
        Assert.True(b.TryGetBox("second", out _));
    }

    [Fact]
    public void MeasuringDoesNotChangeWhatIsDrawn()
    {
        string svg = $"<svg {Ns} viewBox='0 0 200 100' width='200' height='100'><g opacity='0'><rect width='50' height='50'/></g><rect x='60' width='30' height='30' fill='blue' opacity='0.5'/></svg>";
        byte[] bytes = Encoding.UTF8.GetBytes(svg);
        var options = new LoadOptions { Configuration = new ImageConfiguration().Add(new SvgFormat()) };
        Rgba32[] before = Image.Load(bytes, options).ToArray<Rgba32>();
        _ = SvgElementBounds.Load(bytes);
        Assert.Equal(before, Image.Load(bytes, options).ToArray<Rgba32>());
        Assert.Equal(0, before[10 * 200 + 10].A);
    }
}
