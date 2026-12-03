using OneImage.Svg.Render;
using Xunit;

namespace OneImage.Svg.Tests;

/// <summary>Bounding boxes of invisible content, images with clip paths, and filter subregions in object bounding box units.</summary>
[Collection(SvgSerial.Name)]
public class SvgKitRegressionTests
{
    private const string Ns = SvgRenderTests.Ns;

    // 20 x 20 units rendered at 20 px: the center of unit (x, y) is the pixel (x, y).
    private static Rgba32[] Render(string body) => SvgRenderTests.Pixels($"<svg {Ns} xmlns:xlink='http://www.w3.org/1999/xlink' viewBox='0 0 20 20'>{body}</svg>", 20);

    private static Rgba32 At(Rgba32[] px, int x, int y) => px[(y * 20) + x];

    // The clip is a circle over the box of the group: a hidden rect makes the box 16 wide, and the visible one sits in its middle.
    private const string Clip = "<clipPath id='c' clipPathUnits='objectBoundingBox'><rect x='0' y='0' width='0.5' height='1'/></clipPath>";

    [Theory]
    [InlineData("visibility='hidden'")]
    [InlineData("opacity='0'")]
    [InlineData("fill='none'")]
    public void AnInvisibleShapeStillCountsInTheBoxAClipIsResolvedAgainst(string hiding)
    {
        // Box x 2..18, so the clip keeps x < 10 only.
        Rgba32[] px = Render(Clip + $"<g clip-path='url(#c)'><rect x='2' y='2' width='16' height='16' {hiding}/><rect x='4' y='4' width='12' height='12' fill='green'/></g>");
        Assert.Equal(255, At(px, 7, 10).A);
        Assert.Equal(0, At(px, 13, 10).A);
    }

    [Fact]
    public void ADisplayNoneShapeDoesNotCountInTheBox()
    {
        // Box x 4..16: the clip keeps x < 10 of it, which is the same pixels, so test with a wider hidden rect: it must not move the edge.
        Rgba32[] px = Render(Clip + "<g clip-path='url(#c)'><rect x='0' y='2' width='20' height='16' display='none'/><rect x='4' y='4' width='12' height='12' fill='green'/></g>");
        Assert.Equal(255, At(px, 9, 10).A);
        Assert.Equal(0, At(px, 11, 10).A);
    }

    private const string Png1 = "data:image/svg+xml;utf8,%3Csvg xmlns='http://www.w3.org/2000/svg' width='12' height='1'%3E%3Crect width='12' height='1' fill='%23080'/%3E%3C/svg%3E";

    [Fact]
    public void ObjectBoundingBoxClipOnASlicedImageUsesTheViewportBox()
    {
        // The image fills x 5..15, y 2..18 (sliced); the clip keeps its middle quarter-to-three-quarters in both directions.
        Rgba32[] px = Render(Clip.Replace("x='0' y='0' width='0.5' height='1'", "x='0.25' y='0.25' width='0.5' height='0.5'", StringComparison.Ordinal)
            + $"<image x='5' y='2' width='10' height='16' preserveAspectRatio='xMidYMid slice' clip-path='url(#c)' href=\"{Png1}\"/>");
        Assert.Equal(0, At(px, 6, 3).A);
        Assert.Equal(0, At(px, 10, 3).A);
        Assert.Equal(255, At(px, 10, 10).A);
    }
}
