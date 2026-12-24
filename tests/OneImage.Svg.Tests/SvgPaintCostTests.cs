using System.Globalization;
using System.Text;

namespace OneImage.Svg.Tests;

/// <summary>Detailed drawings full of long thin shapes paint little, however large their bounding boxes are.</summary>
[Collection(SvgSerial.Name)]
public class SvgPaintCostTests
{
    [Fact]
    public void ThousandsOfThinDiagonalsAreDrawn()
    {
        var sb = new StringBuilder($"<svg {SvgRenderTests.Ns} width='1000' height='1000'>");
        for (int i = 0; i < 1100; i++)
        {
            double x = (i * 2000.0 / 1100) - 1000;
            sb.Append(CultureInfo.InvariantCulture, $"<path d='M{x} 0h1L{x + 1001} 1000h-1z'/>");

            // A thin curved band, whose box is mostly empty as well.
            sb.Append(CultureInfo.InvariantCulture, $"<path d='M0 {i % 900}C300 {(i % 900) + 300} 600 {(i % 900) - 300} 1000 {i % 900}v1C600 {(i % 900) - 299} 300 {(i % 900) + 301} 0 {(i % 900) + 1}z' fill='#888'/>");
        }

        sb.Append("</svg>");
        Image image = Image.Load(Encoding.UTF8.GetBytes(sb.ToString()), SvgRenderTests.Options);
        Rgba32[] pixels = image.ToArray<Rgba32>();
        Assert.Contains(pixels, p => p.A == 255);
    }
}
